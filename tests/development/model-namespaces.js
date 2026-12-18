'use strict';
const { spawnSync } = require('node:child_process');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');

const vectors = [
    ['Model="Desktop"', 'Desktop'],
    ['Model="vm:Desktop" xmlns:vm="cpp-namespace:One::Models"', 'One::Models::Desktop'],
    ['xmlns:alias="cpp-namespace:One::Models" Model="alias:Desktop"', 'One::Models::Desktop'],
    ['xmlns:vm="clr-namespace:One.Models" Model="vm:Desktop"', 'One.Models.Desktop'],
    ['Model="One.Models.Desktop"', 'One.Models.Desktop'],
    ['Model="v-m&#58;Desk&#x74;op" xmlns:v-m="cpp-namespace:One&#58;:Models"', 'One::Models::Desktop'],
    ['xmlns:v="clr-namespace:_A.B2" Model="v:_Desktop2"', '_A.B2._Desktop2'],
    ['xmlns:v="cpp-namespace:A" Model="v:' + 'B'.repeat(509) + '"', 'A::' + 'B'.repeat(509)],
    ['xmlns:v="cpp-namespace:A" Model="v:' + 'B'.repeat(510) + '"'],
    ['xmlns:v="cpp-namespace:A" Model="v:Bad.Name"'],
    ['xmlns:v="clr-namespace:A" Model="v:1Bad"'],
    ['xmlns:v="cpp-namespace:A.B" Model="v:Desktop"'],
    ['xmlns:v="clr-namespace:A::B" Model="v:Desktop"'],
    ['xmlns:v="urn:components" Model="v:Desktop"'],
    ['Model="One..Desktop"'],
    ['Model="One::Desktop"'],
    ['Model="Desktop" Model="Other"'],
    ['Model="vm:Desktop"'],
    ['xmlns:vm="cpp-namespace:A" xmlns:vm="cpp-namespace:B" Model="vm:Desktop"'],
    ['xmlns:vm="cpp-namespace:A::" Model="vm:Desktop"'],
    ['xmlns:vm="clr-namespace:A..B" Model="vm:Desktop"'],
    ['xmlns:vm="cpp-namespace:Bad-Name" Model="vm:Desktop"'],
    ['Model="1Bad"'],
    ['Model="' + 'A'.repeat(512) + '"', 'A'.repeat(512)],
    ['Model="' + 'A'.repeat(513) + '"']
].map(([attributes, model]) => ({ text: '<Window xmlns="urn:sunfleck:v1" ' + attributes + '><Grid/></Window>', model }));
module.exports = vectors;

if (require.main === module) {
    const exe = process.argv[2];
    const compiler = path.resolve(process.platform === 'win32' && !exe.endsWith('.exe') ? exe + '.exe' : exe);
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'fleck-model-'));
    const run = (cmd, args) => spawnSync(cmd, args, { cwd: dir, encoding: 'utf8', windowsHide: true });
    try {
        const runtime = [];
        for (const { text, model } of vectors) {
            const resource = runtime.length + '.bin';
            runtime.push({ text, model, resource });
            fs.writeFileSync(path.join(dir, 'page.fleck'), text);
            const result = run(compiler, ['--format', 'binary', '--source-map', 'page.map', 'page.fleck', 'page.bin']);
            assert.equal(result.status === 0, !!model, text + result.stderr);
            if (!model) {
                assert.match(result.stderr, /page.fleck:1:\d+/);
                continue;
            }
            assert.equal(JSON.parse(fs.readFileSync(path.join(dir, 'page.map'))).model, model);
            if (process.env.SUNFLECK_IDENTITY_TESTS) {
                fs.copyFileSync(path.join(dir, 'page.bin'), path.join(dir, resource));
            }
            const cpp = run(compiler, ['--format', 'cpp', '--symbol', 'fixture', 'page.fleck', 'page.hpp']);
            assert.equal(cpp.status === 0, !model.includes('.'), text + cpp.stderr);
            if (model === 'One::Models::Desktop' && process.argv[3]) {
                const header = fs.readFileSync(path.join(dir, 'page.hpp'), 'utf8');
                assert.equal(header.split('std::same_as<Model, ::One::Models::Desktop>').length, 4);
                const code = '#include "page.hpp"\nnamespace One::Models { class Desktop {}; }\nnamespace Other { class Desktop {}; }\n' +
                    'void test(sunfleck::App& app, TYPE::Desktop& model){sunfleck::generated::fixture::bind(app, model);}\n';
                for (const type of ['One::Models', 'Other']) {
                    fs.writeFileSync(path.join(dir, 'test.cpp'), code.replace('TYPE', type));
                    const build = run('cl.exe', ['/nologo', '/std:c++20', '/EHsc', '/Zs', '/I' + path.resolve(process.argv[3]), 'test.cpp']);
                    assert.equal(build.status === 0, type !== 'Other', build.stdout + build.stderr);
                }
            }
        }
        if (process.env.SUNFLECK_IDENTITY_TESTS) {
            fs.writeFileSync(path.join(dir, 'vectors.json'), JSON.stringify(runtime));
            const test = run('dotnet', [path.resolve(process.env.SUNFLECK_IDENTITY_TESTS), '--model-identity', 'vectors.json']);
            assert.equal(test.status, 0, test.stdout + test.stderr);
            console.log('Runtime XML, binary and snapshot checks passed', runtime.length);
        }
        console.log('Model namespace vectors passed', vectors.length);
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
}
