'use strict';
const v = require('vscode');
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

exports.run = async () => {
    const root = v.workspace.workspaceFolders[0].uri.fsPath;
    const result = { vscode: v.version, cpp: v.extensions.getExtension('ms-vscode.cpptools')?.packageJSON.version, matches: [] };
    const save = () => fs.writeFileSync(process.env.SUNFLECK_SYMBOL_REPORT, JSON.stringify(result, null, 2));
    const started = Date.now();
    try {
        const doc = await v.workspace.openTextDocument(path.join(root, 'src/Views/MainWindow.fleck'));
        await v.window.showTextDocument(doc);
        const extension = v.extensions.getExtension('sunfleck.sunfleck');
        await extension.activate();
        result.extension = extension.extensionPath;
        const status = () => v.commands.executeCommand('sunfleck.symbolStatus', true);
        result.status = await status();
        assert.equal(result.status.extensionVersion, result.status.version);
        assert.equal(path.relative(path.join(extension.extensionPath, 'server/Sunfleck.Development.dll'), result.status.dll), '');
        if (process.env.SUNFLECK_EXPECT_CLANG) {
            assert.equal(path.relative(process.env.SUNFLECK_EXPECT_CLANG, result.status.libclang), '');
        }
        const text = doc.getText();
        result.scope = process.env.SUNFLECK_CURRENT_PAGE === '1' ? 'current-page' : 'original-command-baseline';
        const views = [doc];
        if (result.scope === 'original-command-baseline') {
            for (const name of fs.readdirSync(path.dirname(doc.fileName)).sort()) {
                if (name !== path.basename(doc.fileName) && name.endsWith('.fleck')) {
                    views.push(await v.workspace.openTextDocument(path.join(path.dirname(doc.fileName), name)));
                }
            }
        }
        const commands = views.flatMap(view => [...view.getText().matchAll(/Command="\{Binding (\w+)\}"/g)]
            .map(match => ({ view, name: match[1], offset: match.index + match[0].indexOf(match[1]) })));
        result.total = commands.length;
        assert.ok(commands.some(command => command.view === doc), 'No command bindings on MainWindow.fleck');
        if (result.scope === 'original-command-baseline') {
            for (const original of require('./desktop-commands.json')) {
                assert.ok(commands.some(command => command.name === original), 'Missing baseline binding ' + original);
            }
        }
        const header = path.join(root, 'src/ViewModels/Desktop.h');
        const lines = fs.readFileSync(header, 'utf8').split(/\r?\n/);
        const query = (view, kind, index) => v.commands.executeCommand('vscode.execute' + kind + 'Provider', view.uri, view.positionAt(index));
        async function check(view, name, index) {
            const list = await query(view, 'Definition', index + 1);
            result.status = await status();
            const rows = list.map(loc => ({ file: (loc.targetUri || loc.uri).fsPath, start: (loc.targetSelectionRange || loc.range || loc.targetRange).start }));
            assert.equal(rows.length, 1, path.basename(view.fileName) + ': ' + name + JSON.stringify(rows));
            const [{ file, start }] = rows;
            assert.equal(path.relative(header, file), '');
            assert.equal(lines[start.line].slice(start.character, start.character + name.length), name);
            return { view: path.basename(view.fileName), name, line: start.line + 1, column: start.character + 1 };
        }
        result.model = await check(doc, 'Desktop', text.indexOf('Desktop'));
        if (process.env.SUNFLECK_EXPECT_CLANG) {
            assert.equal(result.status.projects[0].backend, 'vscode+libclang', JSON.stringify(result.status));
        }
        result.coldMs = Date.now() - started;
        const warm = Date.now();
        await check(doc, 'Desktop', text.indexOf('Desktop'));
        result.warmMs = Date.now() - warm;
        save();
        for (const { view, name, offset } of commands) {
            result.matches.push(await check(view, name, offset));
            save();
        }
        result.definitionMs = Date.now() - started;
        result.views = {};
        for (const view of views) {
            const bindings = commands.filter(command => command.view === view);
            const first = bindings[0];
            const diagnostics = v.languages.getDiagnostics(view.uri).map(d => [d.code, d.message]);
            assert.ok(!diagnostics.some(([code, message]) => code === 'unknown_attribute' || message.includes('CornerMode')),
                path.basename(view.fileName) + ': ' + JSON.stringify(diagnostics));
            if (!first) {
                continue;
            }
            const completions = (await query(view, 'CompletionItem', first.offset)).items.map(item => item.label);
            const hover = (await query(view, 'Hover', first.offset + 2)).map(h => h.contents.map(c => c.value));
            assert.ok(hover.flat().some(s => s.replaceAll('\\', '').includes(first.name)));
            const missing = bindings.filter(binding => !completions.includes(binding.name));
            assert.equal(missing.length, 0, 'Missing commands: ' + missing.map(binding => binding.name).join(', '));
            result.views[path.basename(view.fileName)] = { count: bindings.length, hover, diagnostics };
        }
        assert.equal(v.window.activeTextEditor.document, doc);
        result.done = true;
    } catch (error) {
        result.failure = error.stack;
        throw error;
    } finally {
        save();
    }
};
