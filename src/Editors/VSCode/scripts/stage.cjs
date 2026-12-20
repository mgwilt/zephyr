'use strict';

const fs = require('node:fs');
const path = require('node:path');
const { buildSync } = require('esbuild');

buildSync({
    entryPoints: ['src/extension.ts'],
    bundle: true,
    external: ['vscode'],
    platform: 'node',
    target: 'node22',
    format: 'cjs',
    outfile: 'out/extension.js'
});

const licenses = [];
for (const [directory, metadata] of Object.entries(require('../package-lock.json').packages)) {
    if (!directory || metadata.dev) {
        continue;
    }

    const file = fs.readdirSync(directory).find(name => /^licen[cs]e\b/i.test(name));
    if (!file) {
        throw new Error(`Missing license for ${directory}.`);
    }
    const { name } = JSON.parse(fs.readFileSync(path.join(directory, 'package.json'), 'utf8'));
    licenses.push(`${name} ${metadata.version}\n\n${fs.readFileSync(path.join(directory, file), 'utf8').trim()}`);
}
fs.writeFileSync('out/ThirdPartyNotices.txt', licenses.join('\n\n') + '\n');

const root = path.resolve(__dirname, '../../../..');
const output = path.resolve(__dirname, '../server');
const bin = path.join(root, 'artifacts/bin/Zephyr.CommandLine/release');
if (!fs.existsSync(path.join(bin, 'Zephyr.LanguageServer.dll'))) {
    throw new Error('Build Zephyr.CommandLine in Release configuration before packaging the editor.');
}

const assets = JSON.parse(fs.readFileSync(path.join(root, 'artifacts/obj/Zephyr.CommandLine/project.assets.json'), 'utf8'));
const roslyn = Object.entries(assets.libraries).find(([key]) => key.startsWith('Microsoft.CodeAnalysis.CSharp/'))[1];
const notices = path.join(assets.project.restore.packagesPath, roslyn.path, 'ThirdPartyNotices.rtf');

if (fs.existsSync(output) && !fs.existsSync(path.join(output, 'zephyr.dll'))) {
    throw new Error('The server directory is reserved for the staged Zephyr build.');
}
fs.rmSync(output, { recursive: true, force: true });
fs.mkdirSync(output);
for (const name of fs.readdirSync(bin)) {
    if (name.endsWith('.dll') || name === 'zephyr.deps.json' || name === 'zephyr.runtimeconfig.json') {
        fs.copyFileSync(path.join(bin, name), path.join(output, name));
    }
}
fs.cpSync(path.join(bin, 'runtimes'), path.join(output, 'runtimes'), { recursive: true });
fs.copyFileSync(path.join(root, 'THIRD-PARTY-NOTICES.md'), path.join(output, 'THIRD-PARTY-NOTICES.md'));
fs.copyFileSync(notices, path.join(output, 'Roslyn.ThirdPartyNotices.rtf'));
