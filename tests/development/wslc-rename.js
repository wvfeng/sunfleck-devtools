'use strict';
const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs');
const { pathToFileURL, fileURLToPath } = require('node:url');

module.exports = async function run(root, send, request) {
    const source = path.join(root, 'src/Views/ActionForm.fleck');
    const text = fs.readFileSync(source, 'utf8');
    const textDocument = {uri: pathToFileURL(source).href};
    send('textDocument/didOpen', {textDocument: {...textDocument, languageId: 'fleck', text, version: 5}});
    const lines = text.split('\n');
    const line = lines.findIndex(row => row.includes('{Binding view.targetLabel}'));
    assert.ok(line >= 0);
    const position = {line, character: lines[line].indexOf('targetLabel') + 2};
    const preview = await request('textDocument/rename', {textDocument, position, newName:'actionTargetLabel'});
    if (!preview) {
        throw new Error('Missing WslcDesktop preview ' + JSON.stringify(await request('sunfleck/status', {})).slice(0,1100));
    }
    const expected = ['src/ViewModels/Desktop.cpp','src/ViewModels/ViewState.h','src/Views/ActionForm.fleck'];
    const files = preview.documentChanges.map(doc => {
        const file = fileURLToPath(doc.textDocument.uri);
        const relative = path.relative(root,file).split(path.sep).join('/');
        assert.ok(expected.includes(relative),relative);
        assert.equal(doc.edits.length,1);
        if (file.endsWith('.fleck')) { assert.equal(doc.textDocument.version,5); }
        const {range:{start,end},newText} = doc.edits[0];
        assert.equal(start.line,end.line);
        assert.equal(fs.readFileSync(file,'utf8').split('\n')[start.line].slice(start.character,end.character),'targetLabel');
        assert.equal(newText,'actionTargetLabel');
        return relative;
    });
    assert.deepEqual(files.sort(),expected);
    console.log('WSLC_EDIT ' + JSON.stringify(preview));
};
