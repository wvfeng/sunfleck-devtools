'use strict';
const v = require('vscode');
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

exports.run = async () => {
    const root = v.workspace.workspaceFolders[0].uri.fsPath;
    const report = { vscode: v.version, platform: process.platform, arch: process.arch };
    try {
        const page = await v.workspace.openTextDocument(path.join(root, 'Main.fleck'));
        await v.window.showTextDocument(page);
        const extension = v.extensions.getExtension('sunfleck.sunfleck');
        await extension.activate();
        const status = () => v.commands.executeCommand('sunfleck.symbolStatus', true);
        report.initial = await status();
        const query = (kind, name, delta = 1) => v.commands.executeCommand('vscode.execute' + kind + 'Provider',
            page.uri, page.positionAt(page.getText().indexOf(name) + delta));
        for (const name of ['Desktop', 'Name']) {
            const hits = await query('Definition', name);
            report.status = await status();
            assert.equal(hits.length, 1, JSON.stringify(report.status));
            const hit = hits[0];
            const file = (hit.targetUri || hit.uri).fsPath;
            const start = (hit.targetSelectionRange || hit.range || hit.targetRange).start;
            assert.equal(file, path.join(root, 'Models.cs'));
            assert.ok(fs.readFileSync(file, 'utf8').split('\n')[start.line].slice(start.character).startsWith(name));
            report[name] = [file, start.line + 1];
        }
        assert.equal(report.status.dll, path.join(extension.extensionPath, 'server/Sunfleck.Development.dll'));
        assert.equal(report.status.extensionVersion, report.status.version);
        assert.equal(report.status.projects[0].backend, 'roslyn');
        const items = await query('CompletionItem', 'Name', 0);
        assert.ok(items.items.some(i => i.label === 'Name'));
        assert.ok((await query('Hover', 'Name')).some(h => h.contents.some(c => c.value.includes('Name'))));
        report.diagnostics = v.languages.getDiagnostics(page.uri).map(d => [d.code, d.message]);
        assert.ok(!report.diagnostics.some(([, message]) => message.includes('CornerMode')));
        report.done = true;
    } catch (error) {
        report.failure = error.stack;
        throw error;
    } finally {
        fs.writeFileSync(process.env.SUNFLECK_SYMBOL_REPORT || path.join(root, '..', 'results.json'), JSON.stringify(report, null, 2));
    }
};
