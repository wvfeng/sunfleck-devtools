'use strict';
const fs = require('node:fs');
const path = require('node:path');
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
