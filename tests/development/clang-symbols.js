'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { spawnSync } = require('node:child_process');
const assert = require('node:assert/strict');
const root = path.resolve(__dirname, '../../out/semantic/clang');
fs.mkdirSync(root, { recursive: true });
const lib = path.resolve(process.argv[3]);
const service = path.resolve(process.argv[2]);
function run(language, file, project = root, flags = []) {
    const db = path.join(root, 'compile_commands.json');
    fs.writeFileSync(db, JSON.stringify([{ file, directory: project, arguments: ['clang', ...flags, '-c', file] }]));
    const child = spawnSync('dotnet', [service, 'clang-worker', lib, db, project, language, 'counter'], { encoding: 'utf8' });
    assert.equal(child.status, 0, child.stderr + child.stdout);
    return JSON.parse(child.stdout).Symbols;
}
const cpp = path.join(root, 'model.cpp');
fs.writeFileSync(cpp, [
    'namespace sunfleck { struct Node {}; struct CancellationToken {}; }',
    'namespace Example {',
    'struct A { void Base() {} void Hide() {} private: void Secret() {} };',
    'struct B { void Other() {} };',
    'struct Desktop : public A, public B { void Hide() {} int Value; const int Count = 1;',
    'void Run(sunfleck::Node); void Later(sunfleck::CancellationToken); int Bad(int); };',
    'void Desktop::Run(sunfleck::Node) {} }'
].join('\n'));
const rows = run('cpp', cpp, root, ['-std=c++17']).filter(s => s.Owner === 'Example::Desktop');
console.log(rows.map(s => [s.Name, s.Access, s.CommandModes, s.Source.Line]));
assert.equal(rows.filter(s => s.Name === 'Hide').length, 1);
assert.ok(rows.some(s => s.Name === 'Base') && rows.some(s => s.Name === 'Other'));
assert.ok(!rows.some(s => s.Name === 'Secret'));
assert.equal(rows.find(s => s.Name === 'Count').Writable, false);
assert.equal(rows.find(s => s.Name === 'Bad').Readable, false);
assert.deepEqual(rows.find(s => s.Name === 'Run').CommandModes, ['Sync']);
assert.equal(rows.find(s => s.Name === 'Run').Source.Line, 7);
assert.deepEqual(rows.find(s => s.Name === 'Later').CommandModes, ['Async']);

const split = path.join(root, 'split');
fs.mkdirSync(split, { recursive: true });
const header = path.join(split, 'Model.h');
const modelFile = path.join(split, 'SplitModel.cpp');
const first = path.join(split, 'First.cpp');
const second = path.join(split, 'Second.cpp');
fs.writeFileSync(header, 'struct SplitModel {\n    void Run();\n    void Run(int);\n};\n');
fs.writeFileSync(modelFile, '#include "Model.h"\n');
fs.writeFileSync(first, '#include "Model.h"\nvoid SplitModel::Run() {}\n');
fs.writeFileSync(second, '#include "Model.h"\nvoid SplitModel::Run(int) {}\n');
const db = path.join(split, 'compile_commands.json');
fs.writeFileSync(db, JSON.stringify([modelFile, first, second].map(file => ({
    file, directory: split, arguments: ['clang++', '-std=c++17', '-c', file]
}))));
const declaration = line => ({ Uri: pathToFileURL(header).href, Line: line, Column: 10 });
const query = JSON.stringify([2, 3].map(line => ({
    Kind: 'definition', Name: 'Run', Owner: 'SplitModel', Source: declaration(line)
})));
const worker = spawnSync('dotnet', [service, 'clang-worker', lib, db, split, 'cpp', 'SplitModel', query], { encoding: 'utf8' });
assert.equal(worker.status, 0, worker.stderr);
const implementations = JSON.parse(worker.stdout).Symbols;
assert.deepEqual(implementations.map(s => [s.Declaration, s.Source.Uri]),
    [[declaration(2), pathToFileURL(first).href], [declaration(3), pathToFileURL(second).href]]);
console.log('C++ overloads resolved to distinct translation units');

if (process.argv[4]) {
    const sample = path.resolve(process.argv[4], 'samples/counter/c/fleck');
    const bindings = run('c', path.join(sample, 'main.c'), sample, ['-I' + path.resolve(process.argv[4], 'core/include')]);
    const cppProject = path.resolve(process.argv[4], 'samples/counter/cpp/fleck');
    const mainModel = run('cpp', path.join(cppProject, 'main.cpp'), cppProject,
        ['-std=c++20', '-I' + path.resolve(process.argv[4], 'core/include')]).filter(s => s.Owner === 'MainModel');
    assert.ok(mainModel.some(s => s.Name === 'count'));
    assert.ok(mainModel.some(s => s.Name === 'increment' && s.CommandModes?.includes('Async')));
    console.log(bindings);
    assert.deepEqual(bindings.map(s => s.Name).sort(), ['caption', 'count', 'increment']);
}
