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
    // Isolate design-time builds from persistent MSBuild nodes that can keep
    // a temporary project directory open on Windows.
    process.env.MSBUILDDISABLENODEREUSE = '1';
    const wslcRoot = process.argv[3] === '--wslc' ? path.resolve(process.argv[4]) : null;
    const renameOnly = wslcRoot !== null || process.argv[3] === '--rename';
    const fixture = fs.mkdtempSync(path.join(os.tmpdir(), 'sunfleck-models-'));
    const model = process.argv[3] && !renameOnly ? path.resolve(process.argv[3]) : path.join(fixture, 'counter.fleckmodel.json');
    if (!process.argv[3] || renameOnly) {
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
            if (q.kind === 'type' && q.name === 'Example::Row') {
                symbols.push(symbol('Row', 'type', 12, 8),
                    { ...symbol('name', 'field', 13, 5), type: 'sunfleck::ObservableProperty<std::string>', writable: true, implementation: true },
                    { ...symbol('depth', 'field', 14, 5), type: 'int', implementation: true },
                    { ...symbol('status', 'method', 15, 5), type: 'std::string', implementation: true },
                    { ...symbol('setStatus', 'setter', 16, 5), type: 'void' });
            }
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
            }, wslcRoot ? 220000 : 30000);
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
            initializationOptions: { trusted: true, libclangPath: broken || process.env.SUNFLECK_TEST_CLANG, modelScopes: renameOnly ? [{
                    uri: pathToFileURL(wslcRoot || fixture).href, modelFiles: [],
                    compileCommands: wslcRoot && process.argv[5] ? path.resolve(process.argv[5]) : undefined
                }] : [],
                symbolBridge: renameOnly || process.env.SUNFLECK_LEGACY === '1' ? undefined :
                { version: 1, capabilities: ['type', 'definition', 'typeDefinition', 'hover'] }, modelFiles: [model], language: 'en' }
        });
        assert.equal(initialized.capabilities.positionEncoding, 'utf-16');
        assert.equal(initialized.capabilities.documentFormattingProvider, true);
        send('initialized', {});
        if (renameOnly) {
            if (wslcRoot) {
                await require('./wslc-rename')(wslcRoot, send, request);
            } else {
                await require('./rename-smoke')(fixture, send, request);
            }
            await request('shutdown', null);
            const exited = once(child, 'exit');
            send('exit', null);
            assert.equal((await exited)[0], 0, stderr);
            return;
        }
        // Query the packaged server before opening a workspace SDK. An older native
        // schema can compile and start successfully while omitting these completions.
        for (const [text, label] of [
            ['<Window><ComboBox><ComboBoxI', 'ComboBoxItem'],
            ['<Window><ListView><ListViewI', 'ListViewItem'],
            ['<Window><TreeView><TreeViewI', 'TreeViewItem'],
            ['<Window><TextBox MaxL', 'MaxLength'],
            ['<Window><DataGrid FrozenColumn', 'FrozenColumnCount'],
            ["<Window><TextBox Text='{Binding Name, Mode=One", 'OneWayToSource']
        ]) {
            const doc = { uri: pathToFileURL(path.join(fixture, label + '.fleck')).href };
            send('textDocument/didOpen', { textDocument: { ...doc, languageId: 'fleck', version: 1, text } });
            const items = await request('textDocument/completion', { textDocument: doc,
                position: { line: 0, character: text.length } });
            assert.ok(items.some(item => item.label === label), 'Check the packaged Core SDK. Missing completion ' + label);
            send('textDocument/didClose', { textDocument: doc });
        }
        console.log('Item containers, text limits, frozen columns and OneWayToSource completions passed');
        // Resolve the installed SDK exactly as a consumer does. No synthetic fleck.types.json.
        const workspaceSdk = path.resolve(__dirname, '../../../sdk/local/windows-x64');
        const sdk = process.env.SUNFLECK_TEST_SDK || (fs.existsSync(workspaceSdk) ? workspaceSdk : null);
        let controlAliases = false;
        if (sdk) {
            const project = path.join(fixture, 'installed-sdk');
            const file = path.join(project, 'src', 'Views', 'ResourceWorkspace.fleck');
            fs.mkdirSync(path.dirname(file), { recursive: true });
            fs.writeFileSync(path.join(project, 'fleck.project.json'), JSON.stringify({ language: 'cpp', sdk: path.relative(project, sdk) }));
            const text = '<Window xmlns="urn:sunfleck:v1"><StackPanel><DataGrid Id="main" ItemsSource="{Binding resourceItems}" SelectedItems="{Binding chosen}" RowDepthPath="Level"><DataGrid.Columns><DataGridTextColumn Header="{Binding Title}" Width="{Binding Size, Mode=TwoWay}" Binding="{Binding Name}"/><DataGridTextColumn Header="Status" Width="2*" Binding="{Binding State}"/></DataGrid.Columns></DataGrid><MenuBar/><ToolBar/></StackPanel></Window>';
            fs.writeFileSync(file, text);
            const doc = { uri: pathToFileURL(file).href };
            const source = path.resolve(sdk, 'include/sunfleck/elements.hpp');
            const lines = fs.readFileSync(source, 'utf8').split(/\r?\n/);
            const diagnostics = wait('textDocument/publishDiagnostics', p => p.uri === doc.uri && p.version === 1);
            send('textDocument/didOpen', { textDocument: { ...doc, languageId: 'fleck', version: 1, text } });
            const issues = (await diagnostics).diagnostics;
            assert.deepEqual(issues.filter(d => ['property_not_bindable', 'invalid_property_value', 'unknown_attribute'].includes(d.code)), []);
            for (const name of ['DataGrid', 'ItemsSource', 'SelectedItems', 'RowDepthPath', 'MenuBar', 'ToolBar']) {
                const hit = await request('textDocument/definition', { textDocument: doc, position: { line: 0, character: text.indexOf(name) + 2 } });
                assert.ok(hit?.uri, 'Missing installed SDK definition for ' + name);
                const actual = require('node:url').fileURLToPath(hit.uri);
                assert.equal(path.relative(source, actual), '', name + ' must go to the selected SDK header');
                const line = lines[hit.range.start.line];
                assert.ok(line.includes(name + 'Property') || line.includes('class ' + name + ' '), name + ' points to ' + line);
            }
            const commands = '<Window xmlns="urn:sunfleck:v1"><StackPanel><Icon Source="Save"/>' +
                '<CommandBar><Button Content="新建"/><Button Icon="Save" Appearance="Primary" Overflow="Never" Content="保存"/></CommandBar>' +
                '</StackPanel></Window>';
            const updated = wait('textDocument/publishDiagnostics', p => p.uri === doc.uri && p.version === 2);
            send('textDocument/didChange', { textDocument: { ...doc, version: 2 }, contentChanges: [{ text: commands }] });
            assert.deepEqual((await updated).diagnostics.filter(d => d.severity === 1), []);
            for (const [prefix, labels] of [['<Icon', ['Icon', 'CommandBar']], ['<Button ', ['Icon', 'Appearance', 'Overflow']]]) {
                const character = commands.indexOf(prefix) + (prefix === '<Icon' ? 1 : prefix.length);
                const items = await request('textDocument/completion', { textDocument: doc, position: { line: 0, character } });
                for (const label of labels) assert.ok(items.some(item => item.label === label), 'Missing command completion ' + label);
            }
            controlAliases = lines.some(line => line.includes('class RangeBase '));
            if (controlAliases) {
                const controls = '<Window xmlns="urn:sunfleck:v1"><StackPanel>' +
                    '<CheckBox IsThreeState="true" IsChecked="null"/><RadioButton IsChecked="true"/>' +
                    '<Switch IsChecked="false"/><Slider Minimum="10" Maximum="200" SmallChange="5" Value="75"/>' +
                    '<ComboBox SelectedIndex="0"><ListItem Text="A"/></ComboBox>' +
                    '<TreeView><TreeItem IsExpanded="true"/></TreeView></StackPanel></Window>';
                const changed = wait('textDocument/publishDiagnostics', p => p.uri === doc.uri && p.version === 3);
                send('textDocument/didChange', { textDocument: { ...doc, version: 3 }, contentChanges: [{ text: controls }] });
                assert.deepEqual((await changed).diagnostics.filter(d => d.severity === 1), []);
                const atControl = field => ({ textDocument: doc, position: { line: 0, character: controls.indexOf(field) + 1 } });
                const states = await request('textDocument/completion', { textDocument: doc,
                    position: { line: 0, character: controls.indexOf('null') } });
                assert.ok(states.some(item => item.label === 'null'), 'Mixed state completion');
                for (const field of ['IsChecked', 'SmallChange', 'SelectedIndex', 'IsExpanded']) {
                    const hit = await request('textDocument/definition', atControl(field));
                    assert.equal(path.relative(source, require('node:url').fileURLToPath(hit.uri)), '');
                    assert.ok(lines[hit.range.start.line].includes(field + 'Property'), 'SDK declaration of ' + field);
                }
                const hover = await request('textDocument/hover', atControl('IsChecked'));
                assert.match(hover.contents.value, /ToggleButton/);
                const invalid = wait('textDocument/publishDiagnostics', p => p.uri === doc.uri && p.version === 4);
                send('textDocument/didChange', { textDocument: { ...doc, version: 4 },
                    contentChanges: [{ text: controls.replace('75', '201').replace('IsChecked="null"', 'IsChecked="null" Value="2"') }] });
                const problems = (await invalid).diagnostics;
                for (const code of ['duplicate_property_alias', 'value_out_of_range']) {
                    assert.ok(problems.some(item => item.code === code), 'Missing ' + code);
                }
            }
            send('textDocument/didClose', { textDocument: doc });
        }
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
                await verify(definition, document);
            } finally {
                const closing = wait('textDocument/publishDiagnostics', p => p.uri === document.uri && p.version === undefined);
                send('textDocument/didClose', { textDocument: document });
                await closing;
            }
        }
        const grid = '<Window xmlns="urn:sunfleck:v1" xmlns:vm="cpp-namespace:Example" Model="Desktop">' +
            '<DataGrid ItemModel="vm:Row" RowDepthPath="depth"><DataGrid.Columns>' +
            '<DataGridTextColumn Binding="{Binding name}"/>' +
            '<DataGridTemplateColumn><DataGridTemplateColumn.CellTemplate><DataTemplate>' +
            '<TextBox Text="{Binding status, Mode=TwoWay}"/></DataTemplate></DataGridTemplateColumn.CellTemplate>' +
            '</DataGridTemplateColumn></DataGrid.Columns></DataGrid></Window>';
        await withPage(fixture, grid, async definition => {
            for (const [token, line] of [['vm:Row', 11], ['name}', 12], ['depth', 13], ['status,', 14]]) {
                const location = await definition(token);
                assert.equal(location?.range.start.line, line, token + JSON.stringify(location));
            }
            const at = token => ({ textDocument: { uri: pathToFileURL(path.join(fixture, 'Page.fleck')).href },
                position: { line: 0, character: grid.indexOf(token) + 1 } });
            for (const token of ['name}', 'status,']) {
                const items = await request('textDocument/completion', at(token));
                assert.ok(items.some(i => i.label === token.slice(0, -1)), JSON.stringify(items));
                assert.ok(!items.some(i => i.label === 'act_collapse'));
            }
        });
        if (process.env.SUNFLECK_TEST_CLANG) {
            for (const project of ['native-a', 'native-b']) {
                const folder = path.join(fixture, project);
                fs.mkdirSync(folder);
                fs.writeFileSync(path.join(folder, 'fleck.project.json'), '{"language":"cpp","compileCommands":"compile_commands.json"}');
                fs.writeFileSync(path.join(folder, 'Model.h'),
                    'namespace sunfleck { template<class T> struct ObservableCollection {}; }\n' +
                    'namespace Example { struct Base { void Run(); }; struct Row { int quantity; }; ' +
                    'struct SplitModel : Base { void Other(); sunfleck::ObservableCollection<Row> rows; ' +
                    'sunfleck::ObservableCollection<int> numbers; }; }');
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
                const source = '<Window xmlns="urn:sunfleck:v1" xmlns:m="cpp-namespace:Example" Model="m:SplitModel"><StackPanel>' +
                    '<Button Command="{Binding Run}"/><Button Command="{Binding Other}"/><TextBlock Text="{Binding rows/quantity}"/>' +
                    '<TextBlock Text="{Binding rows.CurrentPosition}"/>' +
                    '<ItemsControl ItemsSource="{Binding numbers}"><ItemsControl.ItemTemplate><DataTemplate>' +
                    '<TextBlock Text="{Binding Value}"/></DataTemplate></ItemsControl.ItemTemplate></ItemsControl>' +
                    '</StackPanel></Window>';
                await withPage(folder, source, async (definition, document) => {
                    assert.equal((await definition('SplitModel'))?.uri, pathToFileURL(path.join(folder, 'Model.h')).href);
                    assert.equal((await definition('quantity'))?.uri, pathToFileURL(path.join(folder, 'Model.h')).href);
                    for (const name of ['quantity', 'CurrentPosition', 'Value']) {
                        const items = await request('textDocument/completion', { textDocument: document,
                            position: { line: 0, character: source.indexOf(name) + 1 } });
                        assert.ok(items.some(item => item.label === name), JSON.stringify(items));
                    }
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
                    assert.equal((await definition('Reused'))?.uri, pathToFileURL(path.join(folder, project + '.cs')).href, JSON.stringify(await request('sunfleck/status', {})));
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
        const literals = windowText.replace('<Grid/>', '<StackPanel><Switch Value="true"/>' +
            '<CheckBox Value="false"/><RadioButton Value="0"/><ToggleButton Value="1"/>' +
            '<Button CommandParameter="007"/></StackPanel>');
        assert.deepEqual(await changeWindow(literals, 5), []);
        const wrongValue = await changeWindow(literals.replace('Switch', 'Slider'), 6);
        assert.ok(wrongValue.some(item => item.code === 'invalid_property_value'));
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
            'public partial class Desktop { public int Count => 1; public int ReadCount() => Count; public System.Collections.ObjectModel.ObservableCollection<Child> Rows { get; } = new(); public bool? Mixed { get; set; } }',
            'public class Base<T> { public T Caption { get; set; } }',
            'public class Child : System.ComponentModel.INotifyPropertyChanged { public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged; public string Name => ""; }',
            'public interface IBaseConfig { decimal Fee { get; set; } }',
            'public interface IConfig : IBaseConfig { System.Guid Key { get; set; } }',
            'public class Details { public System.DateTime? Due { get; set; } }',
            '[System.ComponentModel.TypeConverter(typeof(System.ComponentModel.StringConverter))] public class Code {}',
            'public class Invoice { public decimal Price { get; set; } public System.DateTime Created { get; set; } ' +
                'public System.DateTimeOffset Changed { get; set; } public int? Quantity { get; set; } public Code Code { get; set; } ' +
                'public int Total { get; set; } public double Ratio { get; set; } public bool Paid { get; set; } ' +
                'public System.DayOfWeek Day { get; set; } ' +
                'public IConfig Config => throw new System.Exception(); public Details Detail { get; } = new(); ' +
                'public System.Collections.Generic.List<int> Numbers { get; } = new(); ' +
                'public System.Collections.Generic.IReadOnlyList<int?> Counts => throw new System.Exception(); ' +
                'public System.Collections.Generic.IEnumerable<System.Guid> Keys => throw new System.Exception(); } }',
            '#nullable enable',
            'namespace Example { using System; using System.Collections.Generic;',
            'public class Selection { public List<int> Values { get; } = new(); public Details? Child { get; private set; }',
            'public int? Selected { get; set; } public System.Windows.Input.ICommand? Save { get; } }',
            'public class Picker { public Selection? Current { get; set; }',
            'public List<int> Numbers { get; } = new(); public List<int?> Counts { get; } = new();',
            'public List<Guid> Keys { get; } = new(); public List<decimal> Prices { get; } = new();',
            'public List<DayOfWeek> Days { get; } = new(); public List<string> Names { get; } = new();',
            'public List<Child> Rows { get; } = new(); public Child? PickRow { get; set; }',
            'public int? PickNumber { get; set; } public int PickTotal { get; set; } public long PickWide { get; set; }',
            'public Guid? PickKey { get; set; } public decimal PickPrice { get; set; } public DateTime? PickDate { get; set; }',
            'public DayOfWeek PickDay { get; set; } public ConsoleColor PickColor { get; set; }',
            'public string? PickName { get; set; } public object? PickAny { get; set; } public int PickReadOnly => 1;',
            'public List<object> Mixed { get; } = new(); public System.Collections.ArrayList Legacy { get; } = new();',
            'public Dictionary<string, Selection> Lookup { get; } = new(); public List<Selection> Choices { get; } = new();',
            'public Selection[] Array { get; } = []; public int[] Fixed { get; } = []; public IReadOnlyList<int> ReadOnly => Fixed;',
            'public bool? Busy { get; set; } public string? 中文属性 { get; set; }',
            'public Position Origin { get; set; } public List<Position> Locations { get; } = new(); }',
            'public struct Position { public int Coordinate { get; set; } }',
            'public class ChoiceList : List<Selection> { } }'
        ].join('\n'));
        const csDoc = { uri: pathToFileURL(path.join(csRoot, 'Main.fleck')).href };
        const csPage = '<Window Model="vm:Desktop" xmlns="urn:sunfleck:v1" xmlns:vm="clr-namespace:Example"><StackPanel>' +
            '<TextBlock Text="{Binding Caption}"/><TextBlock Text="{Binding User.Name}"/><TextBox Text="{Binding Count, Mode=TwoWay}"/>' +
            (controlAliases ? '<CheckBox IsThreeState="true" IsChecked="{Binding Mixed}"/>' : '') + '</StackPanel></Window>';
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
        if (controlAliases && csStatus?.backend === 'roslyn') {
            const checked = await request('textDocument/completion', csAt('Mixed'));
            assert.ok(checked.some(i => i.label === 'Mixed'), 'A writable bool? is a three-state binding source');
            assert.equal((await request('textDocument/definition', csAt('Mixed')))?.range.start.line, 2);
            assert.ok(!csDiagnostics.some(d => d.code === 'type_mismatch' && d.message.includes('Mixed')));
        }
        await withPage(csRoot, '<Window xmlns="urn:sunfleck:v1" xmlns:vm="clr-namespace:Example" Model="vm:Desktop">' +
            '<DataGrid ItemModel="vm:Child"><DataGrid.Columns>' +
            '<DataGridTextColumn Header="{Binding Caption}" Binding="{Binding Name}"/>' +
            '</DataGrid.Columns></DataGrid></Window>', async definition => {
            assert.equal((await definition('vm:Child')).range.start.line, 4);
            assert.equal((await definition('Name}')).range.start.line, 4);
            assert.equal((await definition('Caption}')).range.start.line, 3);
        });
        const typed = '<Window xmlns="urn:sunfleck:v1" xmlns:vm="clr-namespace:Example" Model="vm:Desktop">' +
            '<DataGrid ItemsSource="{Binding Rows}"><DataGrid.Columns>' +
            '<DataGridTextColumn Header="{Binding Caption}" Binding="{Binding Name}"/>' +
            '</DataGrid.Columns></DataGrid></Window>';
        await withPage(csRoot, typed, async definition => {
            assert.equal((await definition('Rows}')).range.start.line, 2);
            assert.equal((await definition('Name}'))?.range.start.line, 4, 'Infer ObservableCollection<Child>');
            assert.equal((await definition('Caption}')).range.start.line, 3);
        });
        const fields = ['Price', 'Created', 'Changed', 'Quantity', 'Code', 'Total', 'Ratio', 'Paid', 'Config.Key', 'Config.Fee', 'Detail.Due'];
        const invoice = '<Window xmlns="urn:sunfleck:v1" Model="Example.Invoice"><StackPanel>' +
            fields.map(field => '<TextBox Text="{Binding ' + field + '}"/>').join('') +
            '<TextBlock Text="{Binding Day}"/><TextBlock Text="{Binding Detail}"/>' +
            '<TextBox DataContext="{Binding Detail}" Text="{Binding Due}"/>' +
            '<ListView ItemsSource="{Binding Numbers}"><ListView.ItemTemplate><DataTemplate>' +
            '<TextBlock Text="{Binding Value}"/></DataTemplate></ListView.ItemTemplate></ListView>' +
            '<ItemsControl ItemsSource="{Binding Keys}"><ItemsControl.ItemTemplate><DataTemplate>' +
            '<TextBlock Text="{Binding Value, Mode=OneWay}"/></DataTemplate></ItemsControl.ItemTemplate></ItemsControl>' +
            '<ItemsControl ItemsSource="{Binding Counts}"><ItemsControl.ItemTemplate><DataTemplate>' +
            '<TextBlock Text="{Binding Value, Mode=OneTime}"/></DataTemplate></ItemsControl.ItemTemplate></ItemsControl>' +
            '</StackPanel></Window>';
        await withPage(csRoot, invoice, async (definition, textDocument) => {
            assert.equal((await definition('Invoice')).range.start.line, 9);
            for (const [name, line] of [['Fee', 5], ['Key}', 6], ['Due}', 7], ['Numbers', 9]]) {
                assert.equal((await definition(name))?.range.start.line, line, name);
            }
            const query = (method, token) => request('textDocument/' + method, {
                textDocument, position: { line: 0, character: invoice.indexOf(token) + 1 }
            });
            for (const field of [...fields, 'Day', 'Detail', 'Numbers', 'Keys', 'Value']) {
                const name = field.split('.').pop();
                const choices = await query('completion', name + '}');
                assert.ok(choices.some(item => item.label === name), field + ' ' + JSON.stringify(choices));
            }
            assert.match((await query('hover', 'Value}')).contents.value, /System\.Int32\.Value\ninteger/);
            assert.match((await query('hover', 'Value,')).contents.value, /System\.Guid\.Value\nstring/);
            assert.match((await query('hover', 'Value, Mode=OneTime')).contents.value, /System\.Int32\?\.Value\nstring/);
            const change = async (version, text) => {
                const updated = wait('textDocument/publishDiagnostics', p => p.uri === textDocument.uri && p.version === version);
                send('textDocument/didChange', { textDocument: { ...textDocument, version }, contentChanges: [{ text }] });
                return (await updated).diagnostics.filter(d => d.severity === 1);
            };
            assert.deepEqual(await change(2, invoice), []);
            const errors = await change(3, invoice.replace('Text="{Binding Price}"', 'IsEnabled="{Binding Price}"')
                .replace('TextBlock Text="{Binding Value}"', 'TextBox Text="{Binding Value}"'));
            assert.ok(errors.some(d => d.code === 'read_only'), JSON.stringify(errors));
            if (process.env.SUNFLECK_REQUIRE_MSBUILD) {
                assert.ok(errors.some(d => d.code === 'type_mismatch'), JSON.stringify(errors));
            }
            // A metadata file can describe Value directly. A live snapshot may only
            // know that Keys is a model, leaving the element contract to Roslyn.
            await request('sunfleck/setModels', { models: [{ name: 'Example.Invoice', properties: [
                ...fields.filter(path => !path.includes('.')).map(path => ({
                    path, type: ({ Total: 'integer', Ratio: 'number', Paid: 'bool' })[path] || 'string', writable: true
                })),
                { path: 'Day', type: 'enum', writable: true },
                { path: 'Config', type: 'model', writable: false },
                { path: 'Detail', type: 'model', writable: false },
                { path: 'Numbers', type: 'model', itemModel: 'System.Int32', itemValueType: 'integer', writable: false },
                { path: 'Counts', type: 'model', itemModel: 'System.Int32?', itemValueType: 'string', writable: false },
                { path: 'Keys', type: 'model', writable: false }
            ] }] });
            assert.deepEqual(await change(4, invoice), []);
            assert.ok((await query('completion', 'Fee}')).some(item => item.label === 'Fee'));
            assert.doesNotMatch((await query('hover', 'Fee}')).contents.value, /Not exported/);
            assert.match((await query('hover', 'Value}')).contents.value, /System\.Int32\.Value\ninteger/);
            assert.match((await query('hover', 'Value,')).contents.value, /System\.Guid\.Value\nstring/);
            await request('sunfleck/setModels', { models: [] });
        });
        const picker = '<Window xmlns="urn:sunfleck:v1" Model="Example.Picker"><StackPanel>' +
            '<ListView ItemsSource="{Binding Numbers}" SelectedItem="{Binding PickNumber}"/>' +
            '<ComboBox ItemsSource="{Binding Counts}" SelectedItem="{Binding PickTotal, Mode=TwoWay}"/>' +
            '<ListView ItemsSource="{Binding Keys}" SelectedItem="{Binding PickKey}"/>' +
            '<ListView ItemsSource="{Binding Prices}" SelectedItem="{Binding PickPrice}"/>' +
            '<ListView ItemsSource="{Binding Days}" SelectedItem="{Binding PickDay}"/>' +
            '<ListView ItemsSource="{Binding Names}" SelectedItem="{Binding PickName}"/>' +
            '<ListView ItemsSource="{Binding Rows}" SelectedItem="{Binding PickRow}"/>' +
            '<ListView ItemsSource="{Binding Numbers}" SelectedItem="{Binding PickAny}"/>' +
            '<ListView ItemsSource="{Binding Numbers}" SelectedItem="{Binding PickReadOnly, Mode=OneWay}"/>' +
            '<ListView ItemsSource="{Binding Current.Values}" SelectedItem="{Binding Current.Selected}"/>' +
            '<ListView DataContext="{Binding Current}" ItemsSource="{Binding Values}" SelectedItem="{Binding Selected}"/>' +
            '<TextBox Text="{Binding Current.Child.Due}"/></StackPanel></Window>';
        await withPage(csRoot, picker, async (definition, textDocument) => {
            for (const [token, line] of [['PickNumber}', 19], ['Current.', 14], ['Values}', 12], ['Selected}', 13], ['Due}', 7]]) {
                assert.equal((await definition(token))?.range.start.line, line, token);
            }
            const complete = (token, text = picker) => request('textDocument/completion', {
                textDocument, position: { line: 0, character: text.indexOf(token) + 1 }
            });
            const choices = async (token, text) => (await complete(token, text)).map(item => item.label).sort();
            assert.deepEqual(await choices('PickNumber}'), ['PickAny', 'PickNumber', 'PickTotal']);
            assert.deepEqual(await choices('PickKey}'), ['PickAny', 'PickKey']);
            assert.deepEqual(await choices('PickDay}'), ['PickAny', 'PickDay']);
            assert.deepEqual(await choices('PickRow}'), ['PickAny', 'PickRow']);
            assert.ok((await choices('PickReadOnly,')).includes('PickReadOnly'));
            assert.ok((await choices('Selected}')).includes('Selected'));
            assert.ok((await choices('Due}')).includes('Due'));
            for (const token of ['Current.Selected', 'Child.Due']) {
                const name = token.split('.')[0];
                const item = (await complete(token)).find(i => i.label === name);
                assert.equal(item?.textEdit.range.end.character, picker.indexOf(token) + name.length, token);
            }
            const change = async (version, text) => {
                const updated = wait('textDocument/publishDiagnostics', p => p.uri === textDocument.uri && p.version === version);
                send('textDocument/didChange', { textDocument: { ...textDocument, version }, contentChanges: [{ text }] });
                return (await updated).diagnostics.filter(d => d.severity === 1);
            };
            assert.deepEqual(await change(2, picker), []);
            const errors = await change(3, picker.replace('PickNumber}', 'PickWide}').replace('PickKey}', 'PickPrice}')
                .replace('PickDay}', 'PickColor}').replace('PickRow}', 'PickTotal}').replace('PickAny}', 'PickReadOnly}')
                .replace('Current.Child.Due', 'Current.Child.Missing'));
            if (process.env.SUNFLECK_REQUIRE_MSBUILD) {
                assert.equal(errors.filter(d => d.code === 'type_mismatch').length, 4, JSON.stringify(errors));
                assert.ok(errors.some(d => d.message.includes('System.Guid') && d.message.includes('System.Decimal')));
                assert.ok(errors.some(d => d.message.includes('System.Int32') && d.message.includes('System.Int64')));
                assert.ok(errors.some(d => d.code === 'read_only'), JSON.stringify(errors));
                assert.ok(errors.some(d => d.code === 'path_missing'), JSON.stringify(errors));
            }
            // Exported metadata can identify types directly. Live snapshots only
            // have the native kind, so recover the selection contract from source.
            await request('sunfleck/setModels', { models: [{ name: 'Example.Picker', properties: [
                { path: 'Numbers', type: 'model', itemModel: 'System.Int32', itemValueType: 'integer', writable: false },
                { path: 'Exported', type: 'string', clrType: 'System.Int32?', writable: true },
                { path: 'Keys', type: 'model', writable: false },
                { path: 'PickKey', type: 'string', writable: true },
                { path: 'Current', type: 'model', writable: true },
                { path: 'Current.Values', type: 'model', writable: false }
            ] }] });
            const live = '<Window xmlns="urn:sunfleck:v1" Model="Example.Picker"><StackPanel>' +
                '<ListView ItemsSource="{Binding Numbers}" SelectedItem="{Binding Exported}"/>' +
                '<ListView ItemsSource="{Binding Keys}" SelectedItem="{Binding PickKey}"/>' +
                '<ListView ItemsSource="{Binding Current.Values}" SelectedItem="{Binding Current.Selected}"/>' +
                '<TextBox Text="{Binding Current.Child.Due}"/></StackPanel></Window>';
            assert.deepEqual(await change(4, live), []);
            assert.ok((await choices('Due}', live)).includes('Due'), 'Null child below a partially resolved model');
            const invalid = await change(5, live.replace('PickKey}', 'Exported}').replace('Child.Due', 'Child.Missing'));
            assert.ok(invalid.some(d => d.code === 'type_mismatch'), JSON.stringify(invalid));
            assert.ok(invalid.some(d => d.code === 'path_missing'), JSON.stringify(invalid));
            await request('sunfleck/setModels', { models: [] });
        });
        const pathsPage = body => '<Window xmlns="urn:sunfleck:v1" Model="Example.Picker"><StackPanel>' + body +
            '</StackPanel></Window>';
        const nestedPaths = pathsPage(
            '<Button Command="{Binding Current.Save}" CommandParameter="{Binding PickDay}" TabIndex="{Binding PickTotal}"/>' +
            '<TextBlock><TextBlock.Text><MultiBinding Converter="Label">' +
            '<Binding Path="Current.Child.Due"/><Binding Path="PickTotal"/></MultiBinding></TextBlock.Text></TextBlock>' +
            '<TextBox Text="{Binding Choices[0].Selected, UpdateSourceTrigger=Explicit}"/>' +
            '<TextBox Text="{Binding Lookup[a.b].Child.Due}"/><TextBox Text="{Binding Array[0].Selected}"/>' +
            '<TextBlock Text="{Binding Array.Length}"/><TextBlock Text="{Binding PickDate.Year}"/>' +
            '<TextBlock Text="{Binding Origin.Coordinate}"/><TextBlock Text="{Binding PickAny.Name}"/>' +
            '<TextBox Text="{Binding 中文属性}"/><TextBox Text="{Binding PickDay}"/>' +
            '<TextBlock IsEnabled="{Binding Busy}" Text="{Binding Current.Selected, FallbackValue=\'missing\', TargetNullValue=\'empty\'}"/>' +
            '<TextBlock Text="{Binding}"/><TextBlock Text="{Binding Path=.}"/>' +
            '<TextBlock Text="{Binding PickPrice, StringFormat=\'Price {0:N2}\'}"/>' +
            '<ListView ItemsSource="{Binding Mixed}" SelectedItem="{Binding PickAny}"/>' +
            '<ListView ItemsSource="{Binding Legacy}" SelectedItem="{Binding PickAny}"/>' +
            '<ItemsControl ItemsSource="{Binding Lookup}"><ItemsControl.ItemTemplate><DataTemplate>' +
            '<StackPanel><TextBlock Text="{Binding Key}"/><TextBlock Text="{Binding Value}"/></StackPanel>' +
            '</DataTemplate></ItemsControl.ItemTemplate></ItemsControl>' +
            '<ItemsControl ItemsSource="{Binding Locations}"><ItemsControl.ItemTemplate><DataTemplate>' +
            '<TextBlock Text="{Binding Coordinate}"/></DataTemplate></ItemsControl.ItemTemplate></ItemsControl>');
        await withPage(csRoot, nestedPaths, async (definition, textDocument) => {
            if (!process.env.SUNFLECK_REQUIRE_MSBUILD) { return; }
            let version = 1;
            const change = async text => {
                ++version;
                const updated = wait('textDocument/publishDiagnostics', p => p.uri === textDocument.uri && p.version === version);
                send('textDocument/didChange', { textDocument: { ...textDocument, version }, contentChanges: [{ text }] });
                return (await updated).diagnostics;
            };
            const labels = async (text, token) => {
                const character = text.indexOf(token) + token.length;
                assert.ok(character >= token.length, token);
                return (await request('textDocument/completion', { textDocument, position: { line: 0, character } })).map(i => i.label);
            };
            for (const [name, line] of [['Save}', 13], ['Due"', 7], ['Selected, Update', 13], ['Due}', 7], ['中文属性}', 26]]) {
                assert.equal((await definition(name))?.range.start.line, line, name);
            }
            const references = await request('textDocument/references', {
                textDocument, position: { line: 0, character: nestedPaths.indexOf('Selected, Update') + 1 }
            });
            assert.equal(references.filter(ref => ref.uri === textDocument.uri).length, 3, JSON.stringify(references));
            for (const [token, name] of [['Current.S', 'Save'], ['Current.Child.D', 'Due'], ['Lookup[a.b].Ch', 'Child'],
                ['Array[0].S', 'Selected'], ['Origin.C', 'Coordinate'], ['UpdateSourceTrigger=E', 'Explicit'],
                ['{Binding Key', 'Key'], ['{Binding Coo', 'Coordinate']]) {
                assert.ok((await labels(nestedPaths, token)).includes(name), token);
            }
            const options = await labels(nestedPaths, 'PickPrice, ');
            assert.ok(options.includes('FallbackValue=') && options.includes('TargetNullValue='), JSON.stringify(options));
            const valid = (await change(nestedPaths)).filter(d => d.severity === 1);
            assert.deepEqual(valid, []);
            const partial = pathsPage('<TextBox Text="{Binding Current.C}"/>');
            await change(partial);
            assert.ok((await labels(partial, 'Current.C')).includes('Child'), 'The intermediate property is getter-only');
            const errors = await change(pathsPage(
                '<TextBlock DataContext="{Binding Current, Mode=OneWay}" Text="{Binding Missing}"/>' +
                '<TextBlock><TextBlock.Text><MultiBinding Converter="Label">' +
                '<Binding Path="Current.Typo.Due"/><Binding Path="PickTotal"/></MultiBinding></TextBlock.Text></TextBlock>' +
                '<TextBlock Text="{Binding Lookup[city].Typo}"/><TextBlock Text="{Binding Choices.Count.Missing}"/>' +
                '<TextBlock Id="label" Text="{Binding Invalid, ElementName=label}"/><TextBlock Text="{Binding Text, ElementName=missing}"/>' +
                '<ListView ItemsSource="{Binding Current}"/><ListView ItemsSource="{Binding Rows}" SelectedItem="{Binding Current}"/>' +
                ['Names', 'Fixed', 'Numbers', 'ReadOnly'].map(path => '<DataGrid SelectionMode="Multiple" ItemsSource="{Binding Numbers}" SelectedItems="{Binding ' +
                    path + '}"/>').join('')));
            for (const [code, count] of [['path_missing', 5], ['element_missing', 1], ['type_mismatch', 5], ['selection_mutability', 1]]) {
                assert.equal(errors.filter(d => d.code === code).length, count, code + ' ' + JSON.stringify(errors));
            }
            const selectedValue = pathsPage(
                '<ComboBox ItemsSource="{Binding Choices}" SelectedValuePath="Selected" SelectedValue="{Binding PickNumber, Mode=TwoWay}"/>' +
                '<ListView ItemsSource="{Binding Choices}" SelectedValuePath="Child.Due" SelectedValue="{Binding PickDate, Mode=TwoWay}"/>' +
                '<TextBox Text="{Binding PickReadOnly, Converter=Label}"/>' +
                '<TextBox Text="{Binding PickPrice, Converter=Label, Mode=TwoWay}"/>');
            const selectedErrors = await change(selectedValue);
            assert.deepEqual(selectedErrors.filter(d => d.severity === 1), []);
            assert.ok((await labels(selectedValue, 'SelectedValuePath="S')).includes('Selected'));
            const keys = await labels(selectedValue, 'SelectedValue="{Binding Pick');
            assert.ok(keys.includes('PickNumber') && keys.includes('PickTotal') && !keys.includes('PickKey'), JSON.stringify(keys));
            const incompatible = await change(selectedValue.replace('PickNumber,', 'PickKey,')
                .replace('Child.Due', 'Child.Missing').replace('PickPrice,', 'PickReadOnly,'));
            for (const code of ['type_mismatch', 'path_missing', 'read_only']) {
                assert.ok(incompatible.some(d => d.code === code), code + ' ' + JSON.stringify(incompatible));
            }
            const views = pathsPage(
                '<StackPanel.BindingGroup><BindingGroup Name="Edit"/></StackPanel.BindingGroup>' +
                '<ComboBox ItemsSource="{Binding Choices}" IsSynchronizedWithCurrentItem="true"/>' +
                '<Slider Minimum="-2.25" Maximum="1.5" SmallChange="0.125" Value="1.375"/>' +
                '<Slider Minimum="{Binding PickPrice}" SmallChange="{Binding PickPrice}" Value="{Binding PickPrice}"/>' +
                '<TextBlock Text="{Binding Choices/}"/><TextBox Text="{Binding Choices/Selected, BindingGroupName=Edit}"/>' +
                '<StackPanel DataContext="{Binding Choices}"><TextBlock Text="{Binding /}"/>' +
                '<TextBox Text="{Binding /Selected, BindingGroupName=Edit}"/></StackPanel>' +
                '<TextBlock Text="{Binding Choices.CurrentItem.Selected}"/>' +
                '<TextBlock IsEnabled="{Binding Choices.IsCurrentBeforeFirst}" Text="{Binding Choices.CurrentPosition}"/>' +
                '<TextBlock><TextBlock.Text><PriorityBinding FallbackValue="none" TargetNullValue="empty">' +
                '<Binding Path="Choices/Child.Due"/><Binding Path="PickTotal" StringFormat="{0:N2}"/>' +
                '</PriorityBinding></TextBlock.Text></TextBlock>' +
                '<TextBox><TextBox.Text><PriorityBinding BindingGroupName="Edit"><Binding Path="PickReadOnly" Converter="Label"/>' +
                '<Binding Path="Current.Selected" Mode="TwoWay" UpdateSourceTrigger="Explicit"/>' +
                '</PriorityBinding></TextBox.Text></TextBox>' +
                '<StackPanel><StackPanel.BindingGroup><BindingGroup Name="Edit"/></StackPanel.BindingGroup>' +
                '<TextBox Text="{Binding PickTotal, BindingGroupName=Edit}"/></StackPanel>');
            const atView = (method, token, extra = {}) => {
                const start = views.indexOf(token);
                assert.ok(start >= 0, token);
                return request('textDocument/' + method, { textDocument,
                    position: { line: 0, character: start + token.length }, ...extra });
            };
            const problems = await change(views);
            assert.deepEqual(problems.filter(d => d.severity <= 2), []);
            for (const [token, name] of [['Choices/S', 'Selected'], ['{Binding /S', 'Selected'],
                ['Choices.CurrentItem.S', 'Selected'], ['Choices/Child.D', 'Due'], ['BindingGroupName=E', 'Edit'],
                ['Choices.CurrentP', 'CurrentPosition'], ['Choices.Is', 'IsCurrentAfterLast'],
                ['<PriorityB', 'PriorityBinding'], ['<StackPanel.BindingG', 'StackPanel.BindingGroup'], ['BindingGroupName="E', 'Edit'],
                ['<BindingGroup N', 'Name'], ['<Binding Path="Current.Selected" M', 'Mode'],
                ['Mode="T', 'TwoWay'], ['UpdateSourceTrigger="E', 'Explicit'],
                ['IsSynchronizedWithCurrentItem="t', 'true'], ['SmallChange="{Binding PickP', 'PickPrice']]) {
                const suggestions = await labels(views, token);
                assert.ok(suggestions.includes(name), token + ' ' + JSON.stringify(suggestions));
            }
            for (const [token, line] of [['Choices/S', 13], ['{Binding /S', 13], ['CurrentItem.S', 13], ['Choices/Child.D', 7]]) {
                assert.equal((await atView('definition', token))?.range.start.line, line, token);
            }
            const selectedRefs = await atView('references', 'Choices/S');
            assert.equal(selectedRefs.filter(ref => ref.uri === textDocument.uri).length, 4, JSON.stringify(selectedRefs));
            assert.match((await atView('hover', 'SmallChange="0.125" Val')).contents.value, /-2\.25.*1\.5/);
            const group = 'BindingGroupName=E';
            assert.equal((await atView('definition', group)).range.start.character, views.indexOf('Edit'));
            assert.equal((await atView('prepareRename', group)).placeholder, 'Edit');
            assert.equal((await atView('references', group, { context: { includeDeclaration: true } })).length, 4);
            const groupEdits = (await atView('rename', group, { newName: '编辑' })).documentChanges[0];
            assert.equal(groupEdits.textDocument.version, version);
            assert.deepEqual(groupEdits.edits.map(e => e.newText), ['编辑', '编辑', '编辑', '编辑']);
            assert.ok(groupEdits.edits.every(e => e.range.start.character < views.lastIndexOf('<BindingGroup ')));
            const shadowed = views.replace('</TextBox><StackPanel><StackPanel.BindingGroup><BindingGroup Name="Edit"',
                '</TextBox><StackPanel><StackPanel.BindingGroup><BindingGroup Name="Child"');
            // The same use would resolve to the nested group after renaming.
            await change(shadowed);
            await assert.rejects(atView('rename', group, { newName: 'Child' }), /conflict/);
            const invalidViews = await change(views.replace('1.375', '1.625').replace('0.125', '0')
                .replace('Choices/Child.Due', 'Choices/Child.Typo').replace('/Selected, BindingGroupName=Edit}', '/Selected, BindingGroupName=Missing}')
                .replace('Current.Selected" Mode=', 'PickReadOnly" Mode=')
                .replace('SmallChange="{Binding PickPrice}', 'SmallChange="{Binding PickName}')
                .replace('<ComboBox', '<DataGrid SelectionMode="Multiple"'));
            for (const code of ['value_out_of_range', 'invalid_property_value', 'binding_group_missing', 'path_missing',
                'type_mismatch', 'read_only', 'current_item_selection']) {
                assert.ok(invalidViews.some(d => d.code === code), code + ' ' + JSON.stringify(invalidViews));
            }
        });
        await withPage(csRoot, '<Window xmlns="urn:sunfleck:v1" Model="Example.ChoiceList">' +
            '<TextBlock Text="{Binding /Selected}"/></Window>', async definition => {
            assert.equal((await definition('Selected}'))?.range.start.line, 13, 'Collection root with current item');
        });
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
        const otherPage = path.join(csRoot, 'Other.fleck');
        fs.writeFileSync(otherPage, csPage.replace('User.Name', 'Caption'));
        fs.writeFileSync(path.join(csRoot, 'old.fleckmap'), '{"bindings":[{"path":"Caption","line":999}]}');
        send('workspace/didChangeWatchedFiles', { changes: [{ uri: pathToFileURL(otherPage).href, type: 1 }] });
        const references = await resolveAt('references', scoped.indexOf('Caption}'));
        assert.equal(references.length, 3, JSON.stringify(references));
        assert.equal(references.filter(r => r.uri === csDoc.uri).length, 1);
        assert.ok(references.every(r => r.range.start.line === 0));
        changeCs(csPage, 3);
        if (process.env.SUNFLECK_REQUIRE_MSBUILD) {
            const where = csAt('Count');
            const prepare = await request('textDocument/prepareRename', where);
            assert.equal(prepare?.placeholder, 'Count', JSON.stringify(prepare));
            const rename = newName => request('textDocument/rename', { ...where, newName });
            const changes = (await rename('Amount')).documentChanges;
            assert.equal(changes.length, 3, JSON.stringify(changes));
            const main = changes.find(c => c.textDocument.uri === csDoc.uri);
            assert.equal(main.textDocument.version, 3);
            assert.equal(main.edits[0].range.start.character, csPage.indexOf('Count'));
            assert.equal(changes.find(c => c.textDocument.uri.endsWith('/Other.fleck')).edits.length, 1);
            const sourceEdits = changes.find(c => c.textDocument.uri.endsWith('/Models.cs')).edits;
            assert.equal(sourceEdits.length, 2, JSON.stringify(changes));
            // Roslyn can minimize edits by retaining a common suffix (Count -> Amount).
            const original = fs.readFileSync(cs, 'utf8');
            const lines = original.split('\n');
            for (const {range: { start, end }, newText} of [...sourceEdits].sort((a,b) =>
                b.range.start.line - a.range.start.line || b.range.start.character - a.range.start.character)) {
                assert.equal(start.line, end.line);
                const line = lines[start.line];
                lines[start.line] = line.slice(0, start.character) + newText + line.slice(end.character);
            }
            assert.equal(lines.join('\n'), original.replace(/\bCount\b/g, 'Amount'));
            assert.ok(changes.filter(c => c.textDocument.uri.endsWith('.fleck')).every(c => c.edits.every(e => e.newText === 'Amount')));
            assert.ok(fs.readFileSync(cs, 'utf8').includes('int Count'), 'Server must only propose edits');
            await assert.rejects(rename('Rows'), /conflict/);
            await assert.rejects(rename('not valid'), /Invalid/);
            assert.equal((await request('textDocument/prepareRename', csAt('Name}')))?.placeholder, 'Name');
            send('sunfleck/sourceBuffers', { documents: [{ uri: pathToFileURL(cs).href, text: '\n' + fs.readFileSync(cs, 'utf8') }] });
            assert.equal(await rename('Amount'), null);
            send('sunfleck/sourceBuffers', { documents: [] });
            console.log('Scoped Fleck and C# rename edits and conflict checks passed');
        }
        const saved = Date.now();
        fs.writeFileSync(cs, fs.readFileSync(cs, 'utf8').replace(/\bCount\b/g, 'Total'));
        send('workspace/didChangeWatchedFiles', { changes: [{ uri: pathToFileURL(cs).href, type: 2 }] });
        assert.equal(await request('textDocument/definition', csAt('Count')), null);
        const afterSave = await request('sunfleck/status', {});
        assert.ok(afterSave.generation > state.generation);
        console.log('C# save and reindex (ms)', Date.now() - saved);
        const csClosed = wait('textDocument/publishDiagnostics');
        send('textDocument/didClose', { textDocument: csDoc });
        await csClosed;
        if (process.env.SUNFLECK_TOOLKIT) {
            const file = path.resolve(process.env.SUNFLECK_TOOLKIT);
            const code = path.join(path.dirname(file), 'Program.cs');
            const original = fs.readFileSync(code, 'utf8');
            const page = '<Window xmlns="urn:sunfleck:v1" Model="Services.Desktop"><StackPanel>' +
                '<Button Command="{Binding EditCommand}" CommandParameter="{Binding Selected}"/>' +
                '<Button Command="{Binding RefreshCommand}"/><TextBlock Text="{Binding Editor.Name}"/></StackPanel></Window>';
            const textDocument = { uri: pathToFileURL(file).href };
            send('textDocument/didOpen', { textDocument: { ...textDocument, version: 1, languageId: 'fleck', text: page } });
            const at = token => ({ textDocument, position: { line: 0, character: page.indexOf(token) + 1 } });
            const definition = token => request('textDocument/definition', at(token));
            for (const [token, origin] of [['EditCommand', 'void Edit('], ['RefreshCommand', 'Task RefreshAsync('],
                ['Selected', 'Service? selected'], ['Name}', 'string name']]) {
                const location = await definition(token);
                assert.ok(location?.uri.endsWith('/Program.cs'), token + JSON.stringify(location));
                assert.ok(original.split('\n')[location.range.start.line].includes(origin), JSON.stringify(location));
            }
            const items = await request('textDocument/completion', at('EditCommand'));
            assert.ok(items.some(i => i.label === 'EditCommand'));
            const before = await definition('Selected');
            send('sunfleck/sourceBuffers', { documents: [{ uri: pathToFileURL(code).href, text: '\n' + original }] });
            assert.equal((await definition('Selected')).range.start.line, before.range.start.line + 1);
            send('sunfleck/sourceBuffers', { documents: [] });
            send('textDocument/didClose', { textDocument });
            console.log('Toolkit generated properties, commands and unsaved edits passed');
        }
        if (process.env.SUNFLECK_COUNTER_CS) {
            const file = path.resolve(process.env.SUNFLECK_COUNTER_CS);
            const source = fs.readFileSync(file, 'utf8');
            const counter = { uri: pathToFileURL(file).href };
            send('textDocument/didOpen', { textDocument: { ...counter, version: 1, languageId: 'fleck', text: source } });
            // Toolkit properties navigate to the original field, not the generated getter.
            for (const [name, declaration] of [['CounterModel', 'CounterModel'], ['Count,', 'count'],
                ['ButtonText', 'buttonText'], ['IncrementCount', 'IncrementCount'], ['Caption', 'Caption']]) {
                const before = source.slice(0, source.indexOf(name)).split('\n');
                const location = await request('textDocument/definition', { textDocument: counter,
                    position: { line: before.length - 1, character: before.at(-1).length + 1 } });
                assert.ok(location?.uri.endsWith('/Program.cs'), name + JSON.stringify(location));
                const line = fs.readFileSync(path.join(path.dirname(file), 'Program.cs'), 'utf8').split('\n')[location.range.start.line];
                assert.ok(line.slice(location.range.start.character).startsWith(declaration), name + ' -> ' + line);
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
        const published = wait('textDocument/publishDiagnostics', p => p.uri === uri);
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
        child.stdin.end();
        if (child.exitCode === null && child.signalCode === null) {
            const stopped = once(child, 'exit');
            child.kill();
            await stopped;
        }
        // MSBuild's design-time host can release its project handles just after LSP exit.
        await fs.promises.rm(fixture, { recursive: true, force: true, maxRetries: 10, retryDelay: 150 });
    }
}

main().catch(error => { console.error(error); process.exitCode = 1; });
