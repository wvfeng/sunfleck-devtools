'use strict';
const vscode = require('vscode');
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

exports.run = async () => {
    const report = { vscode: vscode.version, matches: [] };
    try {
        const extension = vscode.extensions.getExtension('sunfleck.sunfleck');
        const roots = vscode.workspace.workspaceFolders;
        assert.deepEqual(roots.map(root => root.name), ['native-a', 'native-b']);
        const pages = await Promise.all(roots.map(root => vscode.workspace.openTextDocument(vscode.Uri.joinPath(root.uri, 'Page.fleck'))));
        await extension.activate();
        for (const index of [0, 1, 0]) {
            const page = pages[index];
            const root = roots[index];
            await vscode.window.showTextDocument(page);
            for (const [symbol, file, line] of [['SplitModel', 'Model.h', 0], ['Run', 'Commands.cpp', 1]]) {
                const locations = await vscode.commands.executeCommand('vscode.executeDefinitionProvider', page.uri,
                    page.positionAt(page.getText().indexOf(symbol) + 2));
                assert.equal(locations.length, 1, JSON.stringify(locations));
                const target = locations[0];
                const uri = target.targetUri || target.uri;
                const start = (target.targetSelectionRange || target.range || target.targetRange).start;
                assert.equal(path.relative(path.join(root.uri.fsPath, file), uri.fsPath), '');
                assert.equal(start.line, line);
                report.matches.push({ root: root.name, symbol, file: uri.fsPath, line: start.line + 1 });
            }
        }
        const status = await vscode.commands.executeCommand('sunfleck.symbolStatus', true);
        assert.equal(path.relative(path.join(extension.extensionPath, 'server/Sunfleck.Development.dll'), status.dll), '');
        report.status = status;
        report.done = true;
    } catch (error) {
        report.failure = error.stack;
        throw error;
    } finally {
        fs.writeFileSync(process.env.SUNFLECK_SYMBOL_REPORT, JSON.stringify(report, null, 2));
    }
};
