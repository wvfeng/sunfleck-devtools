'use strict';
const vscode = require('vscode');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

module.exports = function definitionChecks(result, until) {
    result.definitions = [];
    return async function verify(file, needle, expectedFile, expectedLine, source) {
        const document = await vscode.workspace.openTextDocument(file);
        const editor = await vscode.window.showTextDocument(document);
        assert.equal(document.languageId, 'fleck');
        assert.equal(vscode.workspace.getConfiguration('sunfleck', document.uri).get('serverPath', ''),
            process.env.SUNFLECK_TEST_DEMO_ROOT ? '${workspaceFolder}/.tools/fleck/Sunfleck.Development.dll' : '');
        const prefix = source ? '{Binding ' : '';
        const offset = document.getText().indexOf(prefix + needle);
        assert.ok(offset >= 0, needle);
        const position = document.positionAt(offset + prefix.length + 1);
        const definitions = await until(() => vscode.commands.executeCommand('vscode.executeDefinitionProvider', document.uri, position),
            values => values?.length > 0, `${needle} has no source definition`);
        assert.equal(definitions.length, 1, needle + ' must have a unique definition');
        const location = definitions[0];
        const uri = location.targetUri || location.uri;
        const range = location.targetSelectionRange || location.range;
        assert.equal(path.basename(uri.fsPath), expectedFile);
        assert.ok(fs.readFileSync(uri.fsPath, 'utf8').split(/\r?\n/)[range.start.line].includes(expectedLine), 'Definition points to the declaration');
        if (source) {
            const expected = source.uri.startsWith('file:') ? vscode.Uri.parse(source.uri) : vscode.Uri.file(source.uri);
            assert.equal(uri.toString(), expected.toString(), needle);
            assert.equal(range.start.line + 1, source.line, needle);
            assert.equal(range.start.character + 1, source.column, needle);
        }
        editor.selection = new vscode.Selection(position, position);
        await vscode.commands.executeCommand('editor.action.revealDefinition');
        const target = await until(() => vscode.window.activeTextEditor,
            current => current?.document.uri.toString() === uri.toString() && current.selection.active.isEqual(range.start),
            `${needle}: actual F12 did not open the source`);
        result.definitions.push({ source: document.uri.toString(), needle, uri: target.document.uri.toString(),
            line: target.selection.active.line + 1, column: target.selection.active.character + 1 });
        result.passed.push(`${needle}-definition-provider-and-F12`);
    };
};
