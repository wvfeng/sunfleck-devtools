'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { isBuiltin } = require('node:module');
const esbuild = require('esbuild');

async function bundle() {
    const root = path.resolve(__dirname, '..');
    process.chdir(root);
    const { metafile } = await esbuild.build({
        entryPoints: { extension: 'extension.js', 'language-client': require.resolve('vscode-languageclient/node') },
        outdir: 'dist',
        platform: 'node',
        target: 'node20',
        format: 'cjs',
        bundle: true,
        minifyWhitespace: true,
        external: ['vscode'],
        metafile: true,
        plugins: [{
            name: 'language-client',
            setup(build) {
                // Keep one observable LanguageClient module for the extension-host tests.
                build.onResolve({ filter: /^vscode-languageclient\/node$/ }, () =>
                    ({ path: './language-client.js', external: true }));
            }
        }]
    });

    for (const output of Object.values(metafile.outputs)) {
        for (const { path: dependency } of output.imports) {
            if (!isBuiltin(dependency) && dependency !== 'vscode' && dependency !== './language-client.js') {
                throw new Error('Unbundled runtime dependency: ' + dependency);
            }
        }
    }

    fs.copyFileSync('../../LICENSE', 'LICENSE');
    // The client resolves this helper relative to __dirname on Linux and macOS.
    const helper = require.resolve('vscode-languageclient/lib/node/terminateProcess.sh');
    fs.copyFileSync(helper, 'dist/terminateProcess.sh');
    if (process.platform !== 'win32') fs.chmodSync('dist/terminateProcess.sh', 0o755);

    const packages = new Set();
    for (const input of Object.keys(metafile.inputs)) {
        const match = input.match(/^(.+\/)?node_modules\/((?:@[^/]+\/)?[^/]+)\//);
        if (match) packages.add(match[0]);
    }
    const notices = [];
    for (const directory of [...packages].sort()) {
        const { name, version } = JSON.parse(fs.readFileSync(directory + 'package.json', 'utf8'));
        const files = fs.readdirSync(directory).filter(file => /^(license|thirdpartynotices)(\..+)?$/i.test(file));
        if (!files.length) throw new Error('Missing license for ' + name);
        notices.push(name + '@' + version, ...files.map(file => fs.readFileSync(directory + file, 'utf8')));
    }
    fs.writeFileSync('dist/ThirdPartyNotices.txt', notices.join('\n\n'));
}

bundle().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
