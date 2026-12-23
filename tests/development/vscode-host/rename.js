'use strict';
const v = require('vscode');
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

exports.run = async () => {
    const folder = v.workspace.workspaceFolders[0].uri.fsPath;
    const report = {};
    try {
        const page = await v.workspace.openTextDocument(path.join(folder, 'Page.fleck'));
        await v.window.showTextDocument(page);
        await v.extensions.getExtension('sunfleck.sunfleck').activate();
        const rename = () => v.commands.executeCommand('vscode.executeDocumentRenameProvider',
            page.uri, page.positionAt(page.getText().indexOf('count}')), 'total');
        report.initial = await v.commands.executeCommand('sunfleck.symbolStatus', true);
        const preview = await rename();
        report.files = preview.entries().map(([file, edits]) => {
            assert.deepEqual(edits.map(e => e.newText), ['total']);
            return path.basename(file.fsPath);
        }).sort();
        assert.deepEqual(report.files, ['Page.cpp','Page.fleck','Page.h']);
        const header = await v.workspace.openTextDocument(path.join(folder,'Page.h'));
        const edit = new v.WorkspaceEdit();
        edit.insert(header.uri, new v.Position(0,0), '// pending\n');
        assert.ok(await v.workspace.applyEdit(edit));
        assert.ok(header.isDirty);
        report.headerLanguage = header.languageId;
        // VS Code reports a rejected prepareRename as an error. Do not accept
        // cancellation, transport failure or a timeout as a successful refusal.
        await assert.rejects(rename(), /The element can't be renamed|无法重命名此元素/);
        report.dirtyRejected = true;
        assert.ok(fs.readFileSync(header.uri.fsPath, 'utf8').includes('int count;'));
        report.status = await v.commands.executeCommand('sunfleck.symbolStatus', true);
        report.done = true;
    } catch (error) {
        report.error = String(error.stack || error);
        report.failure = await v.commands.executeCommand('sunfleck.symbolStatus', true);
        throw error;
    } finally {
        fs.writeFileSync(process.env.SUNFLECK_SYMBOL_REPORT, JSON.stringify(report,null,2));
    }
};
