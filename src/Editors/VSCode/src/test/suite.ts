import * as assert from 'node:assert/strict';
import { writeFileSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import * as vscode from 'vscode';

async function until(description: string, check: () => boolean | Promise<boolean>): Promise<void> {
    const deadline = Date.now() + 30000;
    while (!await check()) {
        if (Date.now() > deadline) {
            const errors = vscode.languages.getDiagnostics().flatMap(([, diagnostics]) =>
                diagnostics.map(item => item.message));
            assert.fail(`Timed out waiting for ${description}. ${errors.join('\n')}`);
        }
        await delay(75);
    }
}

// The VS Code extension test host imports this entry point from outside the VSIX.
export async function run(): Promise<void> {
    const text = 'static class Test { static verified int Cost(int n) ensures result == n; => n + 1; }';
    const document = await vscode.workspace.openTextDocument({ language: 'zephyr', content: text });
    const editor = await vscode.window.showTextDocument(document);
    const name = document.positionAt(text.indexOf('Cost') + 1);
    const diagnostics = () => vscode.languages.getDiagnostics(document.uri).filter(item => item.source === 'Zephyr');
    const hasHover = async (expected: string) => {
        const hover = await vscode.commands.executeCommand<vscode.Hover[]>(
            'vscode.executeHoverProvider', document.uri, name);
        // vscode-languageclient turns LSP plaintext into escaped Markdown.
        return hover.some(item => item.contents.some(content =>
            typeof content !== 'string' && content.value.replace(/&nbsp;|\u00a0/g, ' ').includes(expected)));
    };
    try {
        await until('a counterexample', () => diagnostics().some(item => item.code === 'ZPH2001'));
        const failure = diagnostics().find(item => item.code === 'ZPH2001')!;
        assert.match(failure.message, /Witness/);
        assert.equal(failure.relatedInformation?.[0].location.range.start.character, text.indexOf('result'));

        const start = text.indexOf(' + 1');
        assert.ok(await editor.edit(edit => edit.delete(
            new vscode.Range(document.positionAt(start), document.positionAt(start + 4)))));
        await until('a successful proof after editing', async () => diagnostics().length === 0 && await hasHover('Verified ·'));
        assert.equal(await vscode.commands.executeCommand('zephyr.pinContracts'), true);
        await until('a pin on the successful proof', () => hasHover('Pinned review'));

        const clause = 'result == n';
        const index = document.getText().indexOf(clause);
        assert.ok(await editor.edit(edit => edit.replace(
            new vscode.Range(document.positionAt(index), document.positionAt(index + clause.length)), 'true')));
        const rejected = () => diagnostics().find(item => item.code === 'ZPH3001');
        await until('a rejected weakening', async () => !!rejected() && await hasHover('Review failed'));
        assert.match(rejected()!.message, /− Ensures/);
        assert.match(rejected()!.message, /\+ Ensures\(true\)/);
        assert.equal(await hasHover('Verified ·'), false);
        await vscode.commands.executeCommand('zephyr.restart');
        await until('the same pin after restarting the server', async () => !!rejected() && await hasHover('Pinned review'));
        assert.equal(await vscode.commands.executeCommand('zephyr.clearContractLock'), true);
        await until('verification without the pin', async () => diagnostics().length === 0 && await hasHover('Verified'));
        assert.equal(await hasHover('Pinned review'), false);

        const local = text.replace('=> n + 1;', '{ refined int x = n where x == n; x++; return n; }');
        assert.ok(await editor.edit(edit => edit.replace(
            new vscode.Range(document.positionAt(0), document.positionAt(document.getText().length)), local)));
        await until('a failed local refinement', () => diagnostics().some(item => item.code === 'ZPH2019'));
        const update = diagnostics().find(item => item.code === 'ZPH2019')!;
        assert.equal(update.range.start.character, local.indexOf('x++'));
        assert.equal(update.relatedInformation?.[0].location.range.start.character, local.indexOf('x == n'));
        assert.match(update.message, /\$local\.x/);
    } finally {
        await vscode.commands.executeCommand('workbench.action.revertAndCloseActiveEditor');
    }

    if (process.env.ZEPHYR_EDITOR_RESULT) {
        writeFileSync(process.env.ZEPHYR_EDITOR_RESULT, 'Zephyr editor tests passed.\n', { flag: 'wx' });
    }
}
