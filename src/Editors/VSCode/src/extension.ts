import * as path from 'node:path';
import * as vscode from 'vscode';
import { LanguageClient, type Executable } from 'vscode-languageclient/node';
import { Reviews } from './reviews';

let client: LanguageClient | undefined;
let pending = Promise.resolve();

function serverOptions(context: vscode.ExtensionContext, configured: string): Executable {
    const file = configured || context.asAbsolutePath('server/zephyr.dll');
    if (!path.isAbsolute(file)) {
        throw new Error('zephyr.serverPath must be an absolute path.');
    }

    // Never resolve a relative executable or a .NET host from the project being edited.
    const managed = path.extname(file).toLowerCase() === '.dll';
    return {
        command: managed ? 'dotnet' : file,
        args: managed ? [file, 'lsp'] : ['lsp'],
        options: { cwd: path.dirname(file), shell: false }
    };
}

async function stop(): Promise<void> {
    const previous = client;
    client = undefined;
    await previous?.dispose();
}

export function activate(context: vscode.ExtensionContext): Promise<void> {
    const output = vscode.window.createOutputChannel('Zephyr', { log: true });
    const reviews = new Reviews(() => client, output);
    const restart = () => {
        pending = pending.then(async () => {
            await stop();
            reviews.refresh();
            if (!vscode.workspace.isTrusted) {
                output.info('Grant workspace trust to enable verification.');
                return;
            }

            const config = vscode.workspace.getConfiguration('zephyr');
            const server = serverOptions(context, config.get<string>('serverPath', ''));
            const groupByFolder = config.get<boolean>('groupByFolder', false);
            reviews.setGrouping(groupByFolder);
            client = new LanguageClient('zephyr', 'Zephyr', server, {
                documentSelector: [
                    { scheme: 'file', language: 'zephyr' },
                    { scheme: 'untitled', language: 'zephyr' }
                ],
                outputChannel: output,
                initializationOptions: () => ({
                    groupByFolder,
                    checkIl: config.get<boolean>('checkIl', false),
                    pinnedReviews: reviews.initializationOptions()
                })
            });
            await client.start();
            reviews.refresh();
        }).catch((error: unknown) => {
            output.error(String(error));
            void vscode.window.showErrorMessage('Zephyr could not start. Check the .NET 10 runtime and Zephyr output.');
        });
        return pending;
    };

    context.subscriptions.push(
        output,
        reviews,
        vscode.commands.registerCommand('zephyr.restart', restart),
        vscode.commands.registerCommand('zephyr.pinContracts', () => reviews.change('pin')),
        vscode.commands.registerCommand('zephyr.loadContractLock', () => reviews.change('load')),
        vscode.commands.registerCommand('zephyr.clearContractLock', () => reviews.change('clear')),
        vscode.window.onDidChangeActiveTextEditor(() => reviews.refresh()),
        vscode.workspace.onDidGrantWorkspaceTrust(restart),
        vscode.workspace.onDidChangeConfiguration(change => {
            if (change.affectsConfiguration('zephyr')) {
                void restart();
            }
        })
    );
    return restart();
}

export async function deactivate(): Promise<void> {
    await pending;
    await stop();
}
