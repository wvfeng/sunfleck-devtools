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
        const commands = [...text.matchAll(/Command="\{Binding (\w+)\}"/g)];
        result.total = commands.length;
        for (const original of require('./desktop-commands.json')) {
            assert.ok(commands.some(m => m[1] === original), 'Missing baseline binding ' + original);
        }
        const header = path.join(root, 'src/ViewModels/Desktop.h');
        const lines = fs.readFileSync(header, 'utf8').split(/\r?\n/);
        const query = (kind, index) => v.commands.executeCommand('vscode.execute' + kind + 'Provider', doc.uri, doc.positionAt(index));
        async function check(name, index) {
            const list = await query('Definition', index + 1);
            result.status = await status();
            const rows = list.map(loc => ({ file: (loc.targetUri || loc.uri).fsPath, start: (loc.targetSelectionRange || loc.range || loc.targetRange).start }));
            assert.equal(rows.length, 1, name + JSON.stringify(rows));
            const [{ file, start }] = rows;
            assert.equal(path.relative(header, file), '');
            assert.equal(lines[start.line].slice(start.character, start.character + name.length), name);
            return { name, line: start.line + 1, column: start.character + 1 };
        }
        result.model = await check('Desktop', text.indexOf('Desktop'));
        if (process.env.SUNFLECK_EXPECT_CLANG) {
            assert.equal(result.status.projects[0].backend, 'vscode+libclang', JSON.stringify(result.status));
        }
        result.coldMs = Date.now() - started;
        const warm = Date.now();
        await check('Desktop', text.indexOf('Desktop'));
        result.warmMs = Date.now() - warm;
        save();
        for (const match of commands) {
            result.matches.push(await check(match[1], match.index + match[0].indexOf(match[1])));
            save();
        }
        result.definitionMs = Date.now() - started;
        const pos = text.indexOf('act_collapse');
        result.completions = (await query('CompletionItem', pos)).items.map(item => item.label);
        result.hover = (await query('Hover', pos + 2)).map(h => h.contents.map(c => c.value));
        result.diagnostics = v.languages.getDiagnostics(doc.uri).map(d => [d.code, d.message]);
        assert.ok(result.hover.flat().some(s => s.replaceAll('\\', '').includes('act_collapse')));
        assert.ok(!result.diagnostics.some(([, m]) => m.includes('CornerMode')));
        assert.ok(commands.every(m => result.completions.includes(m[1])), 'Missing commands: ' +
            commands.filter(m => !result.completions.includes(m[1])).map(m => m[1]).join(', '));
        assert.equal(v.window.activeTextEditor.document, doc);
        result.done = true;
    } catch (error) {
        result.failure = error.stack;
        throw error;
    } finally {
        save();
    }
};
