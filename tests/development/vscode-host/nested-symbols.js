'use strict';
const v = require('vscode');
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

exports.run = async () => {
    const folder = v.workspace.workspaceFolders[0].uri.fsPath;
    const result = {};
    try {
        const page = await v.workspace.openTextDocument(path.join(folder, 'Page.fleck'));
        await v.window.showTextDocument(page);
        await v.extensions.getExtension('sunfleck.sunfleck').activate();
        const status = () => v.commands.executeCommand('sunfleck.symbolStatus', true);
        const query = (kind, name, delta = 1) => v.commands.executeCommand('vscode.execute' + kind + 'Provider',
            page.uri, page.positionAt(page.getText().indexOf(name) + delta));
        const hit = async (name, expected) => {
            const matches = await query('Definition', name);
            assert.equal(matches.length, 1, name + JSON.stringify(matches));
            const loc = matches[0];
            const file = (loc.targetUri || loc.uri).fsPath;
            const start = (loc.targetSelectionRange || loc.range || loc.targetRange).start;
            const line = fs.readFileSync(file, 'utf8').split('\n')[start.line];
            assert.equal(path.basename(file), expected, name);
            assert.ok(line.slice(start.character).startsWith(name), name + line);
            result[name] = [file, start.line + 1];
        };
        await status();
        await hit('Desktop', 'Desktop.h');
        await hit('cli', 'Desktop.h');
        await hit('log', 'Desktop.h');
        await hit('append', 'Desktop.cpp');
        const items = await query('CompletionItem', 'title', 0);
        assert.ok(items.items.some(i => i.label === 'title'), JSON.stringify(items.items.map(i => i.label)));
        const hover = await query('Hover', 'append');
        assert.ok(hover.some(h => h.contents.some(c => c.value.includes('append'))));
        const header = path.join(folder, 'Desktop.h');
        const initial = await status();
        assert.ok(fs.existsSync(path.join(folder, '.sunfleck-test-fixture')));
        const start = Date.now();
        fs.writeFileSync(header, fs.readFileSync(header, 'utf8').replace('int title;', 'int renamed;'));
        const deadline = start + 30000;
        while (Date.now() < deadline) {
            await new Promise(resolve => setTimeout(resolve, 150));
            const info = await status();
            if (info.generation <= initial.generation || info.projects[0]?.state === 'indexing') { continue; }
            const fresh = (await query('CompletionItem', 'title', 0)).items.map(i => i.label);
            if (fresh.includes('renamed') && !fresh.includes('title')) {
                result.saveMs = Date.now() - start;
                result.backend = info.projects[0].backend;
                break;
            }
        }
        assert.ok(result.saveMs, 'Index did not refresh');
        assert.equal(v.window.activeTextEditor.document, page);
        const editor = v.window.activeTextEditor;
        const original = page.getText();
        const replace = async text => {
            const end = page.positionAt(page.getText().length);
            assert.ok(await editor.edit(edit => edit.replace(new v.Range(new v.Position(0, 0), end), text)));
        };
        result.vectors = 0;
        for (const { text, model } of require('../model-namespaces')) {
            await replace(text);
            const limit = Date.now() + 10000;
            while (true) {
                await new Promise(resolve => setTimeout(resolve, 100));
                const info = await status();
                const models = info.projects.map(p => p.model);
                const errors = v.languages.getDiagnostics(page.uri).filter(d => String(d.code?.value ?? d.code).startsWith('fleck_'));
                if ((model ? models.length === 1 && models[0] === model : !models.length) && !!errors.length === !model) {
                    break;
                }
                assert.ok(Date.now() < limit, JSON.stringify({ text, models, errors }));
            }
            if (!model) {
                const matches = await query('Definition', 'Model="', 7);
                assert.equal(matches?.length ?? 0, 0, text);
            }
            result.vectors++;
        }
        await replace(original.replaceAll('vm:', 'alias:').replace('xmlns:vm=', 'xmlns:alias='));
        await hit('Desktop', 'Desktop.h');
        await replace(original);
        await page.save();
        result.status = await status();
        result.done = true;
    } catch (e) {
        result.error = e.stack;
        throw e;
    } finally {
        fs.writeFileSync(process.env.SUNFLECK_SYMBOL_REPORT, JSON.stringify(result, null, 2));
    }
};
