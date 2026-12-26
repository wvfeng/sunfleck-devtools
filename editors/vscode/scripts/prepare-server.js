'use strict';
const fs = require('node:fs');
const path = require('node:path');

const extension = path.resolve(__dirname, '..');
const source = path.resolve(process.argv[2] || path.join(extension, '..', '..', 'out', 'devtools', 'tools', 'development'));
const destination = path.join(extension, 'server');
const required = ['Sunfleck.Development.dll', 'Sunfleck.dll', 'Sunfleck.Development.runtimeconfig.json', 'Sunfleck.Development.deps.json',
    'Sunfleck.ComponentGenerator.dll', 'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll',
    'Microsoft.CodeAnalysis.Workspaces.MSBuild.dll', 'Microsoft.CodeAnalysis.CSharp.Workspaces.dll', 'Microsoft.Build.Locator.dll',
    'BuildHost-netcore/Microsoft.CodeAnalysis.Workspaces.MSBuild.BuildHost.dll', 'types/Elements.cs', 'types/Components.cs'];
for (const name of required) {
    if (!fs.existsSync(path.join(source, name))) {
        throw new Error(`缺少 ${name}，请先构建 sunfleck_development 或传入其输出目录。`);
    }
}
const locator = path.join(source, 'Microsoft.Build.Locator.dll');
const hostLocator = path.join(source, 'BuildHost-netcore', 'Microsoft.Build.Locator.dll');
if (!fs.readFileSync(locator).equals(fs.readFileSync(hostLocator))) {
    throw new Error('语言服务必须使用 BuildHost-netcore 的 MSBuild Locator。请重新构建服务。');
}
const native = fs.readdirSync(source).filter(name => /^(lib)?sunfleck_native\.(dll|so|dylib)$/.test(name));
if (native.length === 0) {
    throw new Error('未找到共享服务所需的 Sunfleck 原生库。');
}
fs.mkdirSync(destination, { recursive: true });
const deps = JSON.parse(fs.readFileSync(path.join(source, 'Sunfleck.Development.deps.json')));
const version = require('../package.json').version;
if (!deps.libraries?.[`Sunfleck.Development/${version}`]) {
    throw new Error(`请使用与扩展版本 ${version} 匹配的 Sunfleck.Development 构建输出。`);
}
const dependencies = Object.values(deps.targets[deps.runtimeTarget.name])
    .flatMap(entry => Object.keys(entry.runtime || {})).map(name => path.basename(name))
    .filter(name => name.endsWith('.dll') && fs.existsSync(path.join(source, name)));
for (const dir of ['BuildHost-netcore', 'BuildHost-net472', 'runtimes']) {
    if (fs.existsSync(path.join(source, dir))) {
        fs.cpSync(path.join(source, dir), path.join(destination, dir), { recursive: true });
    }
}
for (const name of new Set([...required, ...native, ...dependencies])) {
    fs.mkdirSync(path.dirname(path.join(destination, name)), { recursive: true });
    fs.copyFileSync(path.join(source, name), path.join(destination, name));
}
console.log(`已准备共享语言服务：${destination}`);
