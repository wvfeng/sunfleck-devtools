'use strict';
const v = require('vscode');
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

exports.run = async () => {
    const folder = v.workspace.workspaceFolders[0].uri.fsPath;
    const result = {};
    try {
        let page = await v.workspace.openTextDocument(path.join(folder, 'Page.fleck'));
        await v.window.showTextDocument(page);
        await v.extensions.getExtension('sunfleck.sunfleck').activate();
        const status = () => v.commands.executeCommand('sunfleck.symbolStatus', true);
        const query = (kind, name, delta = 1) => v.commands.executeCommand('vscode.execute' + kind + 'Provider',
            page.uri, page.positionAt(page.getText().indexOf(name === 'name' ? 'name}' : name) + delta));
        const hit = async (name, expected) => {
            const matches = await query('Definition', name);
            assert.equal(matches.length, 1, name + JSON.stringify(matches));
            const loc = matches[0];
            const file = (loc.targetUri || loc.uri).fsPath;
            const start = (loc.targetSelectionRange || loc.range || loc.targetRange).start;
            const line = fs.readFileSync(file, 'utf8').split('\n')[start.line];
            assert.equal(path.basename(file), expected, name);
            assert.ok(line.slice(start.character).startsWith(name), name + line);
            result[expected === 'Models.cs' ? 'managed-' + name : name] = [file, start.line + 1];
        };
        await status();
        await hit('Desktop', 'Desktop.h');
        for (const name of ['Row', 'rows', 'title', 'depth', 'name', 'status']) {
            await hit(name, 'Desktop.h');
        }
        const suggestions = (await query('CompletionItem', 'name}', 0)).items.map(i => i.label);
        assert.ok(suggestions.includes('name') && !suggestions.includes('title'), JSON.stringify(suggestions));
        const rowTypes = (await query('CompletionItem', 'vm:Row', 3)).items.map(i => i.label);
        assert.ok(rowTypes.includes('vm:Row'), JSON.stringify(rowTypes));
        const hover = await query('Hover', 'name}');
        assert.ok(hover.some(h => h.contents.some(c => c.value.includes('name'))), JSON.stringify(hover));
        result.suggestions = suggestions;
        const errors = v.languages.getDiagnostics(page.uri).filter(d => d.severity === v.DiagnosticSeverity.Error);
        assert.deepEqual(errors.map(d => d.message), []);
        page = await v.workspace.openTextDocument(path.join(folder, 'typed-rows', 'Page.fleck'));
        await v.window.showTextDocument(page);
        await hit('Rows', 'Models.cs');
        await hit('RowName', 'Models.cs');
        await hit('Title', 'Models.cs');
        const rowMembers = (await query('CompletionItem', 'RowName', 0)).items.map(i => i.label);
        assert.ok(rowMembers.includes('RowName') && !rowMembers.includes('Title'), JSON.stringify(rowMembers));
        const codes = () => v.languages.getDiagnostics(page.uri).map(d => d.code?.value ?? d.code);
        for (let i = 0; i < 50 && !codes().includes('item_model_mismatch'); ++i) {
            await new Promise(resolve => setTimeout(resolve, 100));
        }
        assert.ok(codes().includes('item_model_mismatch'), JSON.stringify(codes()));
        result.managed = { rowMembers, diagnostics: codes() };
        const preview = await v.commands.executeCommand('vscode.executeDocumentRenameProvider',
            page.uri, page.positionAt(page.getText().indexOf('Title}') + 1), 'Description');
        assert.ok(preview, 'Expected a scoped rename edit');
        const files = preview.entries().map(([uri]) => path.basename(uri.fsPath)).sort();
        assert.deepEqual(files, ['Models.cs', 'Page.fleck']);
        assert.ok(page.getText().includes('Title}'), 'Rename preview must not edit the document');
        result.rename = files;
        if (process.env.SUNFLECK_TOOLKIT) {
            page = await v.workspace.openTextDocument(process.env.SUNFLECK_TOOLKIT);
            await v.window.showTextDocument(page);
            const definition = async name => {
                const locations = await query('Definition', name);
                assert.equal(locations.length, 1, name + JSON.stringify(locations));
                const loc = locations[0];
                assert.equal(path.basename((loc.targetUri || loc.uri).fsPath), 'Program.cs');
                return (loc.targetSelectionRange || loc.range || loc.targetRange).start;
            };
            const origin = await definition('Selected}');
            const references = await query('Reference', 'Selected}');
            assert.equal(references.length, 2, JSON.stringify(references));
            const commands = await query('CompletionItem', 'Action}', 0);
            assert.ok(commands.items.some(item => item.label === 'EditCommand'));
            const editor = await v.window.showTextDocument(page);
            const offset = page.getText().indexOf('Action}');
            await editor.edit(edit => edit.replace(new v.Range(page.positionAt(offset), page.positionAt(offset + 6)), 'EditCommand'));
            const command = await definition('EditCommand}');
            const code = await v.workspace.openTextDocument(path.join(path.dirname(page.uri.fsPath), 'Program.cs'));
            assert.ok(code.lineAt(command.line).text.includes('void Edit('));
            assert.ok(code.lineAt(origin.line).text.includes('Service? selected'));
            result.toolkit = { command, origin, references: references.length };
            await v.commands.executeCommand('workbench.action.files.revert');
        }
        result.status = await status();
        result.done = true;
    } catch (e) {
        result.error = e.stack;
        result.failureStatus = await v.commands.executeCommand('sunfleck.symbolStatus', true);
        throw e;
    } finally {
        fs.writeFileSync(process.env.SUNFLECK_SYMBOL_REPORT, JSON.stringify(result, null, 2));
    }
};
