'use strict';
// Exercise a real stdio server, including the one copied into an editor package.
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const path = require('node:path');
const fs = require('node:fs');
const os = require('node:os');
const { pathToFileURL } = require('node:url');

async function main() {
    const server = path.resolve(process.argv[2]);
    const fixture = fs.mkdtempSync(path.join(os.tmpdir(), 'sunfleck-models-'));
    const model = process.argv[3] ? path.resolve(process.argv[3]) : path.join(fixture, 'counter.fleckmodel.json');
    if (!process.argv[3]) {
        fs.writeFileSync(model, JSON.stringify({ version: 1, models: [{
            name: 'CCounter', properties: [{ path: 'Counter.Value', type: 'integer', writable: false,
                source: { uri: pathToFileURL(path.join(fixture, 'model.h')).href, line: 1, column: 1 } }]
        }] }));
    }
    let hold = false;
    let held;
    const header = path.join(fixture, 'src', 'ViewModels', 'Desktop.h');
    const cpp = path.join(path.dirname(header), 'Desktop.cpp');
    const alternateHeader = path.join(path.dirname(header), 'Other.hpp');
    function bridge(message) {
        const { project, queries } = message.params;
        const symbol = (name, kind, line, column, file = header) => ({ name, kind, owner: kind === 'type' ? '' : 'Desktop',
            source: { uri: pathToFileURL(file).href, line, column } });
        const results = queries.map(q => {
            const symbols = [];
            if (q.kind === 'type' && q.name === 'Desktop' && !project.document.endsWith('vectors.fleck')) {
                symbols.push(symbol('Desktop', 'type', 5, 8), symbol('act_collapse', 'method', 9, 10), symbol('act_projects', 'method', 10, 10));
                if (fs.existsSync(alternateHeader)) { symbols.push(symbol('Desktop', 'type', 1, 7, alternateHeader)); }
            } else if (q.kind === 'definition' && q.name === 'act_projects') {
                symbols.push(symbol('act_projects', 'implementation', 2, 15, cpp));
            }
            return { symbols, complete: false, origin: symbols.length ? 'fixture' : null,
                reason: symbols.length ? undefined : 'Native symbol backend unavailable.' };
        });
        const reply = () => writeFrame({ id: message.id, result: { generation: project.generation, results } });
        if (hold) { held = reply; }
        else if (queries.some(q => q.name === 'UnavailableModel')) { setTimeout(reply, 30); }
        else { reply(); }
    }
    const broken = process.env.SUNFLECK_BROKEN_CLANG && path.join(fixture, 'libclang.dll');
    if (broken) {
        fs.writeFileSync(broken, 'invalid library');
        fs.writeFileSync(path.join(fixture, 'compile_commands.json'), '[]');
    }
    const child = spawn(process.env.DOTNET_HOST_PATH || 'dotnet', [server, 'lsp', '--stdio', `--clientProcessId=${process.pid}`], { stdio: 'pipe', windowsHide: true });
    let buffered = Buffer.alloc(0);
    let stderr = '';
    let sequence = 0;
    const waiting = new Map();
    child.stderr.on('data', data => { stderr = (stderr + data).slice(-32768); });
    function fail(error) {
        for (const { reject, timeout } of waiting.values()) {
            clearTimeout(timeout);
            reject(error);
        }
        waiting.clear();
    }
    child.on('error', fail);
    child.on('exit', code => {
        if (waiting.size > 0) {
            fail(new Error(`LSP exited with ${code}: ${stderr}`));
        }
    });
    child.stdout.on('data', data => {
        buffered = Buffer.concat([buffered, data]);
        try {
            while (true) {
                const headerEnd = buffered.indexOf('\r\n\r\n');
                if (headerEnd < 0) {
                    break;
                }
                const header = buffered.subarray(0, headerEnd).toString('ascii');
                const match = /^Content-Length: (\d+)$/m.exec(header);
                assert.ok(match, `Unexpected stdout: ${header}`);
                const length = Number(match[1]);
                if (buffered.length < headerEnd + 4 + length) {
                    break;
                }
                const message = JSON.parse(buffered.subarray(headerEnd + 4, headerEnd + 4 + length).toString('utf8'));
                buffered = buffered.subarray(headerEnd + 4 + length);
                if (message.method === 'sunfleck/querySymbols') {
                    assert.notEqual(process.env.SUNFLECK_LEGACY, '1');
                    bridge(message);
                    continue;
                }
                const key = message.id === undefined ? message.method : message.id;
                const pending = waiting.get(key);
                if (pending && pending.accepts(message.params)) {
                    clearTimeout(pending.timeout);
                    waiting.delete(key);
                    if (message.error) {
                        pending.reject(new Error(JSON.stringify(message.error)));
                    } else {
                        pending.resolve(message.id === undefined ? message.params : message.result);
                    }
                }
            }
        } catch (error) {
            fail(error);
        }
    });
    function wait(key, accepts = () => true) {
        return new Promise((resolve, reject) => {
            const timeout = setTimeout(() => {
                waiting.delete(key);
                reject(new Error(`Timed out waiting for ${key}: ${stderr}`));
            }, 30000);
            waiting.set(key, { resolve, reject, timeout, accepts });
        });
    }
    function send(method, params, id) {
        writeFrame({ method, params, id });
    }
    function writeFrame(frame) {
        const data = Buffer.from(JSON.stringify({ jsonrpc: '2.0', ...frame }));
        child.stdin.write(`Content-Length: ${data.length}\r\n\r\n`);
        child.stdin.write(data);
    }
    function request(method, params) {
        const id = ++sequence;
        const result = wait(id);
        send(method, params, id);
        return result;
    }
    try {
        const initialized = await request('initialize', {
            capabilities: { textDocument: { completion: { completionItem: { snippetSupport: true } } } },
            initializationOptions: { trusted: true, libclangPath: broken || process.env.SUNFLECK_TEST_CLANG, symbolBridge: process.env.SUNFLECK_LEGACY === '1' ? undefined :
                { version: 1, capabilities: ['type', 'definition', 'typeDefinition', 'hover'] }, modelFiles: [model], language: 'en' }
        });
        assert.equal(initialized.capabilities.positionEncoding, 'utf-16');
        assert.equal(initialized.capabilities.documentFormattingProvider, true);
        send('initialized', {});
        const view = path.join(fixture, 'src', 'Views', 'MainWindow.fleck');

        fs.mkdirSync(path.dirname(view), { recursive: true });
        fs.mkdirSync(path.dirname(header), { recursive: true });
        fs.writeFileSync(path.join(fixture, 'fleck.project.json'), '{"language":"cpp"}');
        fs.writeFileSync(header, [
            '// struct Desktop {};',
            'class Desktop;',
            'namespace other { struct Desktop {}; }',
            'const char* label = "class Desktop {";',
            'struct Desktop',
            '{',
            '    // void act_collapse() {}',
            '    struct Nested { void act_collapse() {} };',
            '    void act_collapse() { act_projects(); }',
            '    void act_projects();',
            '};',
            'struct Other { void act_projects() {} };'
        ].join('\r\n'));
        const windowText = '<Window xmlns="urn:sunfleck:v1" Model="Desktop" CornerMode="Adaptive"><Grid/></Window>';
        const windowDoc = { uri: pathToFileURL(view).href };
        const at = token => ({ textDocument: windowDoc, position: { line: 0, character: windowText.indexOf(token) + 2 } });
        const opened = wait('textDocument/publishDiagnostics', p => p.uri === windowDoc.uri && p.version === 1);
        send('textDocument/didOpen', { textDocument: { ...windowDoc, version: 1, languageId: 'fleck', text: windowText } });
        assert.deepEqual((await opened).diagnostics, []);
        const desktop = await request('textDocument/definition', at('Desktop'));
        if (process.env.SUNFLECK_LEGACY === '1') {
            assert.equal(desktop, null);
            await request('shutdown', null);
            const exit = once(child, 'exit');
            send('exit', null);
            assert.equal((await exit)[0], 0);
            return;
        }
        if (broken) {
            const info = await request('sunfleck/status', {});
            assert.match(info.projects[0].reason, /worker exited/);
        }
        assert.equal(desktop.uri, pathToFileURL(header).href);
        assert.deepEqual(desktop.range.start, { line: 4, character: 7 });

        async function withPage(folder, text, verify) {
            const document = { uri: pathToFileURL(path.join(folder, 'Page.fleck')).href };
            const opening = wait('textDocument/publishDiagnostics', p => p.uri === document.uri && p.version === 1);
            send('textDocument/didOpen', { textDocument: { ...document, version: 1, languageId: 'fleck', text } });
            await opening;
            const definition = name => request('textDocument/definition', {
                textDocument: document, position: { line: 0, character: text.indexOf(name) + 1 }
            });
            try {
                await verify(definition);
            } finally {
                const closing = wait('textDocument/publishDiagnostics', p => p.uri === document.uri && p.version === undefined);
                send('textDocument/didClose', { textDocument: document });
                await closing;
            }
        }
        if (process.env.SUNFLECK_TEST_CLANG) {
            for (const project of ['native-a', 'native-b']) {
                const folder = path.join(fixture, project);
                fs.mkdirSync(folder);
                fs.writeFileSync(path.join(folder, 'fleck.project.json'), '{"language":"cpp","compileCommands":"compile_commands.json"}');
                fs.writeFileSync(path.join(folder, 'Model.h'),
                    'namespace Example { struct Base { void Run(); }; struct SplitModel : Base { void Other(); }; }');
                fs.writeFileSync(path.join(folder, 'SplitModel.cpp'), '#include "Model.h"\n');
                fs.writeFileSync(path.join(folder, 'Commands.cpp'), '#include "Model.h"\nvoid Example::Base::Run() {}\n');
                fs.writeFileSync(path.join(folder, 'Other.cpp'), '#include "Model.h"\nvoid Example::SplitModel::Other() {}\n');
                fs.writeFileSync(path.join(folder, 'compile_commands.json'), JSON.stringify(
                    ['SplitModel.cpp', 'Commands.cpp', 'Other.cpp'].map(file => ({
                        directory: folder, file: path.join(folder, file), arguments: ['clang++', '-std=c++17', '-c', file]
                    }))));
            }
            for (const project of ['native-a', 'native-b', 'native-a']) {
                const folder = path.join(fixture, project);
                await withPage(folder, '<Window xmlns="urn:sunfleck:v1" xmlns:m="cpp-namespace:Example" Model="m:SplitModel"><StackPanel>' +
                    '<Button Command="{Binding Run}"/><Button Command="{Binding Other}"/></StackPanel></Window>', async definition => {
                    assert.equal((await definition('SplitModel'))?.uri, pathToFileURL(path.join(folder, 'Model.h')).href);
                    for (const [name, file] of [['Run', 'Commands.cpp'], ['Other', 'Other.cpp']]) {
                        const location = await definition(name);
                        assert.equal(location?.uri, pathToFileURL(path.join(folder, file)).href, JSON.stringify(location));
                        assert.equal(location.range.start.line, 1);
                    }
                });
            }
            console.log('C++ split translation units and sibling project isolation passed');
        }
        if (process.env.SUNFLECK_REQUIRE_MSBUILD) {
            const folder = path.join(fixture, 'managed');
            fs.mkdirSync(path.join(folder, 'dependency'), { recursive: true });
            const projectXml = contents => '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>' +
                '<EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup>' + contents + '</ItemGroup></Project>';
            fs.writeFileSync(path.join(folder, 'dependency', 'Shared.csproj'), projectXml('<Compile Include="Shared.cs"/>'));
            fs.writeFileSync(path.join(folder, 'dependency', 'Shared.cs'), 'namespace Reference; public class Shared { public string Caption { get; } = ""; }');
            for (const name of ['Alpha', 'Beta']) {
                fs.writeFileSync(path.join(folder, name + '.csproj'), projectXml(
                    '<Compile Include="' + name + '.cs"/><ProjectReference Include="dependency/Shared.csproj"/>'));
                fs.writeFileSync(path.join(folder, name + '.cs'),
                    'namespace Example; public class Reused : Reference.Shared { public int Count { get; } }');
            }
            const settings = path.join(folder, 'fleck.project.json');
            fs.writeFileSync(settings, JSON.stringify({ language: 'csharp', project: 'Alpha.csproj' }));
            await withPage(folder, '<Window xmlns="urn:sunfleck:v1" Model="Example.Reused"><StackPanel>' +
                '<TextBlock Text="{Binding Count}"/><TextBlock Text="{Binding Caption}"/></StackPanel></Window>', async definition => {
                for (const project of ['Alpha', 'Beta', 'Alpha']) {
                    assert.equal((await definition('Reused'))?.uri, pathToFileURL(path.join(folder, project + '.cs')).href);
                    assert.equal((await definition('Count'))?.uri, pathToFileURL(path.join(folder, project + '.cs')).href);
                    assert.equal((await definition('Caption'))?.uri, pathToFileURL(path.join(folder, 'dependency', 'Shared.cs')).href);
                    fs.writeFileSync(settings, JSON.stringify({ language: 'csharp', project: (project === 'Alpha' ? 'Beta' : 'Alpha') + '.csproj' }));
                    send('workspace/didChangeWatchedFiles', { changes: [{ uri: pathToFileURL(settings).href, type: 2 }] });
                }
            });
            console.log('C# explicit project switching and referenced source passed');
        }

        // An asynchronous empty result must replace the initial indexing hint,
        // even when no backend supplied symbols or a complete model.
        const unavailableDoc = { uri: pathToFileURL(path.join(path.dirname(view), 'Unavailable.fleck')).href };
        const indexing = wait('textDocument/publishDiagnostics', p => p.uri === unavailableDoc.uri && p.version === 1);
        send('textDocument/didOpen', { textDocument: { ...unavailableDoc, version: 1, languageId: 'fleck',
            text: '<Window xmlns="urn:sunfleck:v1" Model="UnavailableModel"><TextBlock Text="{Binding Missing}"/></Window>' } });
        assert.match((await indexing).diagnostics.find(d => d.code === 'model_uncertain').message, /index is incomplete/);
        const unavailable = await wait('textDocument/publishDiagnostics', p => p.uri === unavailableDoc.uri && p.version === 1);
        assert.equal(unavailable.uri, unavailableDoc.uri);
        const unavailableStatus = await request('sunfleck/status', {});
        const backendReason = unavailableStatus.projects.find(p => p.model === 'UnavailableModel').reason;
        assert.ok(backendReason);
        assert.equal(unavailable.diagnostics.find(d => d.code === 'model_uncertain').message, backendReason);
        const unavailableClosed = wait('textDocument/publishDiagnostics', p => p.uri === unavailableDoc.uri && p.version === undefined);
        send('textDocument/didClose', { textDocument: unavailableDoc });
        await unavailableClosed;

        fs.writeFileSync(cpp, 'void other::Desktop::act_projects() {}\nvoid Desktop::act_projects() {}');
        const commands = windowText.replace('<Grid/>', '<StackPanel>' +
            '<Button Command="{Binding act_collapse}"/><Button Command="{Binding Path=act_projects}"/>' +
            '<Button DataContext="{Binding Child}" Command="{Binding act_collapse}"/></StackPanel>');
        async function changeWindow(text, version) {
            const report = wait('textDocument/publishDiagnostics');
            send('textDocument/didChange', { textDocument: { ...windowDoc, version }, contentChanges: [{ text }] });
            return (await report).diagnostics;
        }
        const commandAt = character => request('textDocument/definition', {
            textDocument: windowDoc, position: { line: 0, character: character + 2 }
        });
        const report = await changeWindow(commands, 2);
        assert.equal(report.filter(d => d.code === 'model_uncertain').length, 1);
        const collapse = await commandAt(commands.indexOf('act_collapse'));
        assert.equal(collapse.uri, desktop.uri);
        assert.deepEqual(collapse.range.start, { line: 8, character: 9 });
        const projects = await commandAt(commands.indexOf('act_projects'));
        assert.equal(projects.uri, pathToFileURL(cpp).href);
        assert.deepEqual(projects.range.start, { line: 1, character: 14 });
        assert.equal(await commandAt(commands.lastIndexOf('act_collapse')), null);
        hold = true;
        const cancel = request('textDocument/hover', { textDocument: windowDoc,
            position: { line: 0, character: commands.indexOf('act_projects') + 2 } });
        const cancelId = sequence;
        await request('textDocument/documentSymbol', { textDocument: windowDoc });
        assert.equal(typeof held, 'function');
        send('$/cancelRequest', { id: cancelId });
        await assert.rejects(cancel, /-32800/);
        hold = false;
        held();
        const metadata = wait('textDocument/publishDiagnostics');
        await request('sunfleck/setModels', { models: [{ name: 'Desktop', properties: [
            { path: 'act_collapse', type: 'command', writable: false, source: { uri: windowDoc.uri, line: 1 } },
            { path: 'act_projects', type: 'command', writable: false, source: { uri: desktop.uri, line: 10, column: 10 } }
        ] }] });
        await metadata;
        assert.deepEqual(await commandAt(commands.indexOf('act_collapse')), collapse);
        assert.equal((await commandAt(commands.indexOf('act_projects'))).uri, desktop.uri);
        await changeWindow(windowText, 3);

        fs.writeFileSync(alternateHeader, 'class Desktop final : public Base {};');
        send('workspace/didChangeWatchedFiles', { changes: [{ uri: pathToFileURL(alternateHeader).href, type: 1 }] });
        const matches = await request('textDocument/definition', at('Desktop'));
        assert.deepEqual(matches.map(item => item.uri).sort(), [desktop.uri, pathToFileURL(alternateHeader).href].sort());
        const selected = wait('textDocument/publishDiagnostics');
        await request('sunfleck/setModels', { models: [{
            name: 'Desktop', source: { uri: desktop.uri, line: 5, column: 8 }, properties: []
        }] });
        await selected;
        assert.deepEqual(await request('textDocument/definition', at('Desktop')), desktop);
        const modes = await request('textDocument/completion', at('Adaptive'));
        assert.ok(modes.some(item => item.label === 'Adaptive'));
        const invalid = await changeWindow(windowText.replace('Adaptive', 'UnknownMode'), 4);
        assert.ok(invalid.some(item => item.code === 'invalid_property_value'));
        const dismissed = wait('textDocument/publishDiagnostics');
        send('textDocument/didClose', { textDocument: windowDoc });
        await dismissed;
        await request('sunfleck/setModels', { models: [] });
        let version = 0;
        const vectorsDoc = { uri: pathToFileURL(path.join(fixture, 'vectors.fleck')).href };
        for (const { text: sample, model: expected } of require('./model-namespaces')) {
            version++;
            const ready = wait('textDocument/publishDiagnostics', p => p.uri === vectorsDoc.uri && p.version === version);
            if (version === 1) {
                send('textDocument/didOpen', { textDocument: { ...vectorsDoc, version, languageId: 'fleck', text: sample } });
            } else {
                send('textDocument/didChange', { textDocument: { ...vectorsDoc, version }, contentChanges: [{ text: sample }] });
            }
            const diagnostics = (await ready).diagnostics;
            assert.equal(diagnostics.some(d => d.code.startsWith('fleck_')), !expected, sample + JSON.stringify(diagnostics));
            const info = await request('sunfleck/status', {});
            const indexed = info.projects.filter(p => p.project.Document === vectorsDoc.uri);
            assert.deepEqual(indexed.map(p => p.model), expected ? [expected] : [], sample + JSON.stringify(info));
        }
        const closingVectors = wait('textDocument/publishDiagnostics', p => p.uri === vectorsDoc.uri && p.version === undefined);
        send('textDocument/didClose', { textDocument: vectorsDoc });
        await closingVectors;

        const componentFile = path.join(path.dirname(view), 'Commands.fleck');
        const hostFile = path.join(path.dirname(view), 'ComponentHost.fleck');
        const componentDoc = { uri: pathToFileURL(componentFile).href };
        const hostDoc = { uri: pathToFileURL(hostFile).href };
        const componentText = '<UserControl xmlns="urn:sunfleck:v1" Namespace="urn:test:views" Class="Commands">' +
            '<Button Command="{Binding Run}"/></UserControl>';
        fs.writeFileSync(componentFile, componentText);
        fs.writeFileSync(path.join(path.dirname(view), 'Shell.fleck'),
            '<UserControl xmlns="urn:sunfleck:v1" xmlns:c="urn:test:views" Namespace="urn:test:views" Class="Shell">' +
            '<c:Commands/></UserControl>');
        const hostText = '<Window xmlns="urn:sunfleck:v1" xmlns:views="urn:test:views" Model="ComponentModel"><Grid>' +
            '<views:Shell Grid.Row="1" Grid.RowSpan="2" DataContext="{Binding Child}"/>' +
            '<views:Shell Grid.Column="1" DataContext="{Binding Child}"/></Grid></Window>';
        fs.writeFileSync(hostFile, hostText);
        const componentModels = [{ name: 'ComponentModel', properties: [
            { path: 'Child', type: 'model', writable: false },
            { path: 'Child.Run', type: 'command', writable: false, source: { uri: desktop.uri, line: 10, column: 10 } },
            { path: 'Other', type: 'model', writable: false }
        ] }];
        await request('sunfleck/setModels', { models: componentModels });
        const componentAt = delta => ({ textDocument: componentDoc, position: { line: 0, character: componentText.indexOf('Run') + delta } });
        const expectDiagnostics = (doc, predicate) => wait('textDocument/publishDiagnostics', p =>
            p.uri === doc.uri && predicate(p.diagnostics));
        const componentOpened = expectDiagnostics(componentDoc, d => d.length === 0);
        send('textDocument/didOpen', { textDocument: { ...componentDoc, version: 1, languageId: 'fleck', text: componentText } });
        await componentOpened;
        assert.equal((await request('textDocument/definition', componentAt(1)))?.uri, desktop.uri);
        assert.ok((await request('textDocument/completion', componentAt(0))).some(item => item.label === 'Run'));
        assert.match((await request('textDocument/hover', componentAt(1))).contents.value, /ComponentModel\.Child\.Run/);
        const hostOpened = expectDiagnostics(hostDoc, () => true);
        send('textDocument/didOpen', { textDocument: { ...hostDoc, version: 1, languageId: 'fleck', text: hostText } });
        assert.ok(!(await hostOpened).diagnostics.some(d => d.code === 'unknown_attribute'));
        const ambiguous = expectDiagnostics(componentDoc, d => d.some(item =>
            item.code === 'model_uncertain' && item.message.includes('No unique model context')));
        send('textDocument/didChange', { textDocument: { ...hostDoc, version: 2 },
            contentChanges: [{ text: hostText.replace('Grid.Column="1" DataContext="{Binding Child}', 'Grid.Column="1" DataContext="{Binding Other}') }] });
        assert.equal((await ambiguous).diagnostics.some(item => item.code === 'path_missing'), false);
        assert.equal(await request('textDocument/definition', componentAt(1)), null);
        const restored = expectDiagnostics(componentDoc, d => d.length === 0);
        send('textDocument/didClose', { textDocument: hostDoc });
        await restored;
        assert.equal((await request('textDocument/definition', componentAt(1)))?.uri, desktop.uri);
        const componentClosed = expectDiagnostics(componentDoc, d => d.length === 0);
        send('textDocument/didClose', { textDocument: componentDoc });
        await componentClosed;
        await request('sunfleck/setModels', { models: [] });

        const csRoot = path.join(fixture, '模型');
        fs.mkdirSync(csRoot);
        fs.writeFileSync(path.join(csRoot, 'fleck.project.json'), JSON.stringify({ language: 'csharp', project: 'Example.csproj' }));
        fs.writeFileSync(path.join(csRoot, 'Example.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>');
        const cs = path.join(csRoot, 'Models.cs');
        fs.writeFileSync(cs, [
            'namespace Other { public class Desktop {} }',
            'namespace Example { public partial class Desktop : Base<string> { public Child User => throw new System.Exception(); }',
            'public partial class Desktop { public int Count => 1; }',
            'public class Base<T> { public T Caption { get; set; } }',
            'public class Child : System.ComponentModel.INotifyPropertyChanged { public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged; public string Name => ""; } }'
        ].join('\n'));
        const csDoc = { uri: pathToFileURL(path.join(csRoot, 'Main.fleck')).href };
        const csPage = '<Window Model="vm:Desktop" xmlns="urn:sunfleck:v1" xmlns:vm="clr-namespace:Example"><StackPanel>' +
            '<TextBlock Text="{Binding Caption}"/><TextBlock Text="{Binding User.Name}"/><TextBox Text="{Binding Count, Mode=TwoWay}"/></StackPanel></Window>';
        const csAt = token => ({ textDocument: csDoc, position: { line: 0, character: csPage.indexOf(token) + 1 } });
        const csOpened = wait('textDocument/publishDiagnostics');
        send('textDocument/didOpen', { textDocument: { ...csDoc, version: 1, languageId: 'fleck', text: csPage } });
        const first = await csOpened;
        assert.ok(!first.diagnostics.some(d => d.code?.startsWith('fleck_') && d.message.includes('model name')), JSON.stringify(first));
        const refreshed = wait('textDocument/publishDiagnostics');
        const csType = await request('textDocument/definition', csAt('Desktop'));
        const state = await request('sunfleck/status', {});
        assert.equal(csType?.range.start.line, 1, JSON.stringify(state));
        const csDiagnostics = (await refreshed).diagnostics;
        const csStatus = state.projects.find(p => p.model === 'Example.Desktop');
        if (process.env.SUNFLECK_REQUIRE_MSBUILD) {
            assert.equal(csStatus.backend, 'roslyn', JSON.stringify(csStatus));
            assert.equal(csStatus.state, 'ready', JSON.stringify(csStatus));
            assert.ok(csDiagnostics.some(d => d.code === 'read_only'), JSON.stringify(csDiagnostics));
            assert.ok(!csDiagnostics.some(d => d.code === 'model_uncertain'));
        }
        for (const [token, line] of [['User', 1], ['Name', 4], ['Caption', 3], ['Count', 2]]) {
            const hit = await request('textDocument/definition', csAt(token));
            assert.equal(hit?.range.start.line, line, token + JSON.stringify(state));
        }
        const nested = await request('textDocument/completion', csAt('Name'));
        assert.ok(nested.some(i => i.label === 'Name'));
        const scoped = '<Window xmlns="urn:sunfleck:v1" Model="Example.Desktop"><StackPanel Id="shell">' +
            '<TextBlock Id="caption" Text="{Binding Caption}"/>' +
            '<TextBlock DataContext="{Binding User}" Text="{Binding Name}"/>' +
            '<TextBlock Text="{Binding Text, ElementName=caption}"/>' +
            '<TextBlock Text="{Binding Width, RelativeSource=FindAncestor, AncestorType=StackPanel}"/>' +
            '<TextBlock Text="{Binding Text, RelativeSource=Self}"/></StackPanel></Window>';
        const changeCs = (text, version) => send('textDocument/didChange', {
            textDocument: { ...csDoc, version }, contentChanges: [{ text }]
        });
        changeCs(scoped, 2);
        const resolveAt = (method, index) => request('textDocument/' + method, {
            textDocument: csDoc, position: { line: 0, character: index + 1 }
        });
        assert.equal((await resolveAt('definition', scoped.indexOf('Name}'))).range.start.line, 4);
        const named = await resolveAt('definition', scoped.lastIndexOf('caption'));
        assert.equal(named.range.start.character, scoped.indexOf('caption'));
        for (const [expression, property] of [['Text, ElementName', 'Text'], ['Width, RelativeSource', 'Width'], ['Text, RelativeSource', 'Text']]) {
            const position = scoped.indexOf(expression);
            const items = await resolveAt('completion', position);
            assert.ok(items.some(i => i.label === property), expression);
            assert.ok((await resolveAt('hover', position)).contents.value.includes(property));
        }
        changeCs(csPage, 3);
        const saved = Date.now();
        fs.writeFileSync(cs, fs.readFileSync(cs, 'utf8').replace('int Count', 'int Total'));
        send('workspace/didChangeWatchedFiles', { changes: [{ uri: pathToFileURL(cs).href, type: 2 }] });
        assert.equal(await request('textDocument/definition', csAt('Count')), null);
        const afterSave = await request('sunfleck/status', {});
        assert.ok(afterSave.generation > state.generation);
        console.log('C# save and reindex (ms)', Date.now() - saved);
        const csClosed = wait('textDocument/publishDiagnostics');
        send('textDocument/didClose', { textDocument: csDoc });
        await csClosed;
        if (process.env.SUNFLECK_COUNTER_CS) {
            const file = path.resolve(process.env.SUNFLECK_COUNTER_CS);
            const source = fs.readFileSync(file, 'utf8');
            const counter = { uri: pathToFileURL(file).href };
            send('textDocument/didOpen', { textDocument: { ...counter, version: 1, languageId: 'fleck', text: source } });
            for (const name of ['CounterModel', 'Count,', 'ButtonText', 'CanIncrement', 'IncrementCount', 'Caption']) {
                const before = source.slice(0, source.indexOf(name)).split('\n');
                const location = await request('textDocument/definition', { textDocument: counter,
                    position: { line: before.length - 1, character: before.at(-1).length + 1 } });
                assert.ok(location?.uri.endsWith('/Program.cs'), name + JSON.stringify(location));
                const line = fs.readFileSync(path.join(path.dirname(file), 'Program.cs'), 'utf8').split('\n')[location.range.start.line];
                assert.ok(line.slice(location.range.start.character).startsWith(name.replace(',', '')), name);
            }
            const status = (await request('sunfleck/status', {})).projects.find(p => p.model === 'CounterModel');
            assert.equal(status.backend, 'roslyn', JSON.stringify(status));
            console.log('Counter C#', status.state, status.reason);
            const closing = wait('textDocument/publishDiagnostics');
            send('textDocument/didClose', { textDocument: counter });
            await closing;
        }
        const uri = pathToFileURL(path.join(fixture, 'sunfleck-lsp-中文.fleck')).href;
        const text = "<Window xmlns='urn:sunfleck:v1' Model='CCounter'><StackPanel><TextBlock Text='🌱'/><TextBlock Text='{Binding Counter.Value}'/></StackPanel></Window>";
        const published = wait('textDocument/publishDiagnostics');
        send('textDocument/didOpen', { textDocument: { uri, version: 1, languageId: 'fleck', text } });
        assert.deepEqual((await published).diagnostics, []);
        const configured = JSON.parse(fs.readFileSync(model, 'utf8'));
        const alternate = path.join(fixture, 'alternate.fleckmodel.json');
        const malformed = path.join(fixture, 'malformed.fleckmodel.json');
        fs.writeFileSync(alternate, JSON.stringify(configured));
        fs.writeFileSync(malformed, '{invalid');
        async function configure(files, accepts = diagnostics => diagnostics.length === 0) {
            const next = wait('textDocument/publishDiagnostics', p => p.uri === uri && accepts(p.diagnostics));
            send('workspace/didChangeConfiguration', { settings: { sunfleck: { modelFiles: files } } });
            return (await next).diagnostics;
        }
        assert.ok((await configure([model, alternate, malformed], d => d.some(item =>
            item.code === 'model_uncertain' && item.message.includes('Multiple metadata files')))).some(item =>
            item.code === 'model_uncertain' && item.message.includes('Multiple metadata files')));
        const dynamic = wait('textDocument/publishDiagnostics', p => p.uri === uri && p.diagnostics.length === 0);
        await request('sunfleck/setModels', { models: configured.models });
        assert.deepEqual((await dynamic).diagnostics, []);
        const reset = wait('textDocument/publishDiagnostics', p => p.uri === uri && p.diagnostics.some(d => d.code === 'model_uncertain'));
        await request('sunfleck/setModels', { models: [] });
        assert.ok((await reset).diagnostics.some(item => item.code === 'model_uncertain'));
        configured.assembly = path.join(fixture, 'missing.dll');
        fs.writeFileSync(alternate, JSON.stringify(configured));
        assert.ok((await configure([alternate, malformed], d => d.some(item =>
            item.code === 'model_uncertain' && item.message.includes('stale')))).some(item =>
            item.code === 'model_uncertain' && item.message.includes('stale')));
        assert.deepEqual(await configure([model, malformed]), []);
        const projectA = pathToFileURL(path.join(fixture, 'project-a')).href;
        const projectB = pathToFileURL(path.join(fixture, 'project-b')).href;
        const secondModel = JSON.parse(fs.readFileSync(model, 'utf8'));
        secondModel.models[0].properties[0].path = 'Counter.Other';
        fs.writeFileSync(alternate, JSON.stringify(secondModel));
        send('workspace/didChangeConfiguration', { settings: { sunfleck: {
            modelScopes: [{ uri: projectA, modelFiles: [model] }, { uri: projectB, modelFiles: [alternate] }]
        } } });
        await request('textDocument/documentSymbol', { textDocument: { uri } });
        for (const [project, binding] of [[projectA, 'Counter.Value'], [projectB, 'Counter.Other']]) {
            const scopedUri = project + '/counter.fleck';
            const pending = wait('textDocument/publishDiagnostics', p => p.uri === scopedUri);
            send('textDocument/didOpen', { textDocument: {
                uri: scopedUri, version: 1, languageId: 'fleck', text: text.replace('Counter.Value', binding)
            } });
            const report = await pending;
            assert.equal(report.uri, scopedUri);
            assert.deepEqual(report.diagnostics, []);
            const closed = wait('textDocument/publishDiagnostics', p => p.uri === scopedUri);
            send('textDocument/didClose', { textDocument: { uri: scopedUri } });
            await closed;
        }
        assert.deepEqual(await configure([model]), []);
        const position = { line: 0, character: text.indexOf('Counter.Value') + 3 };
        const definition = await request('textDocument/definition', { textDocument: { uri }, position });
        assert.ok(definition.uri.endsWith('model.h'));
        const hover = await request('textDocument/hover', { textDocument: { uri }, position });
        assert.ok(hover.contents.value.includes('integer'));
        const tokens = await request('textDocument/semanticTokens/full', { textDocument: { uri } });
        assert.ok(tokens.data.length > 0);
        const format = options => request('textDocument/formatting', { textDocument: { uri }, options });
        const edits = await format({ tabSize: 2, insertSpaces: true });
        assert.equal(edits.length, 5);
        const formatted = edits.reduceRight((value, { range, newText }) => {
            assert.equal(range.start.line, 0);
            assert.equal(range.end.line, 0);
            return value.slice(0, range.start.character) + newText + value.slice(range.end.character);
        }, text);
        assert.equal(formatted, "<Window xmlns='urn:sunfleck:v1' Model='CCounter'>\n  <StackPanel>\n    <TextBlock Text='🌱'/>\n    <TextBlock Text='{Binding Counter.Value}'/>\n  </StackPanel>\n</Window>");
        const tabs = await format({ tabSize: 8, insertSpaces: false });
        assert.equal(tabs[1].newText, '\n\t\t');
        send('textDocument/didChange', { textDocument: { uri, version: 2 }, contentChanges: [{ text: formatted }] });
        assert.deepEqual(await format({ tabSize: 2, insertSpaces: true }), []);
        const partial = "<Window xmlns='urn:sunfleck:v1' Model='CCounter'><TextBlock Text='{Binding Counter.";
        const changed = wait('textDocument/publishDiagnostics');
        send('textDocument/didChange', { textDocument: { uri, version: 3 }, contentChanges: [{ text: partial }] });
        assert.ok((await changed).diagnostics.length > 0);
        const items = await request('textDocument/completion', { textDocument: { uri }, position: { line: 0, character: partial.length } });
        assert.ok(items.some(item => item.label === 'Counter.Value'));
        assert.deepEqual(await format({ tabSize: 2, insertSpaces: true }), []);
        const mixed = "<Window xmlns='urn:sunfleck:v1'><TextBlock>前 <Run/> 后</TextBlock></Window>";
        send('textDocument/didChange', { textDocument: { uri, version: 4 }, contentChanges: [{ text: mixed }] });
        assert.deepEqual(await format({ tabSize: 2, insertSpaces: true }), []);
        const crlf = "<Window xmlns='urn:sunfleck:v1'>\r\n<TextBlock Text='原样'/>\r\n</Window>";
        send('textDocument/didChange', { textDocument: { uri, version: 5 }, contentChanges: [{ text: crlf }] });
        const crlfEdits = await format({ tabSize: 2, insertSpaces: true });
        assert.deepEqual(crlfEdits, [{
            range: { start: { line: 0, character: crlf.indexOf('\r') }, end: { line: 1, character: 0 } },
            newText: '\r\n  '
        }]);
        await request('shutdown', null);
        const exited = once(child, 'exit');
        send('exit', null);
        const [code] = await exited;
        assert.equal(code, 0, stderr);
    } finally {
        fs.rmSync(fixture, { recursive: true, force: true });
        child.stdin.end();
        if (child.exitCode === null) {
            child.kill();
        }
    }
}

main().catch(error => { console.error(error); process.exitCode = 1; });
