import * as vscode from 'vscode';
import type { LanguageClient } from 'vscode-languageclient/node';

type Action = 'pin' | 'load' | 'clear';
type Review = { scope: string, lockText: string, hash: string, methodCount: number };
type Cleared = { scope: string, lockText: null };

/** Keep the exact approved text in this window, including across server restarts. */
export class Reviews implements vscode.Disposable {
    private readonly pinned = new Map<string, Review>();
    private readonly status = vscode.window.createStatusBarItem('zephyr.review', vscode.StatusBarAlignment.Right, 5);
    private grouped = false;

    public constructor(private readonly client: () => LanguageClient | undefined,
        private readonly output: vscode.LogOutputChannel) {
        this.status.name = 'Zephyr pinned contracts';
    }

    public dispose(): void {
        this.status.dispose();
        this.pinned.clear();
    }

    public setGrouping(grouped: boolean): void {
        if (this.grouped !== grouped && this.pinned.size > 0) {
            this.pinned.clear();
            void vscode.window.showWarningMessage('Zephyr grouping changed. Pin the reviewed contracts again for the new scope.');
        }
        this.grouped = grouped;
        this.refresh();
    }

    public initializationOptions(): { scope: string, lockText: string }[] {
        return Array.from(this.pinned.values(), ({ scope, lockText }) => ({ scope, lockText }));
    }

    public refresh(): void {
        const document = vscode.window.activeTextEditor?.document;
        const uri = document?.languageId === 'zephyr' && this.client()?.code2ProtocolConverter.asUri(document.uri);
        const scope = uri && this.grouped && uri.startsWith('file://') ? uri.slice(0, uri.lastIndexOf('/') + 1) : uri;
        const review = scope && this.pinned.get(scope);
        if (!review) {
            this.status.hide();
            return;
        }

        this.status.text = '$(lock) Zephyr ' + review.hash.slice(0, 12);
        this.status.tooltip = `Pinned contracts for ${review.methodCount} method(s)\n${review.scope}\nSHA-256 ${review.hash}`;
        this.status.show();
    }

    public async change(action: Action): Promise<boolean> {
        const client = this.client();
        const document = vscode.window.activeTextEditor?.document;
        if (!vscode.workspace.isTrusted || !client?.isRunning() || document?.languageId !== 'zephyr') {
            const reason = 'Open a Zephyr document in a trusted workspace with the verifier running.';
            this.output.error(reason);
            void vscode.window.showErrorMessage(reason);
            return false;
        }

        const textDocument = client.code2ProtocolConverter.asVersionedTextDocumentIdentifier(document);
        try {
            let lockText: string | undefined;
            if (action === 'load') {
                const selection = await vscode.window.showOpenDialog({
                    title: 'Select a reviewed Zephyr contract lock',
                    openLabel: 'Pin Contracts',
                    filters: { 'Zephyr contract locks': ['json'] },
                    canSelectMany: false
                });
                if (!selection?.length) {
                    return false;
                }

                const file = selection[0];
                if ((await vscode.workspace.fs.stat(file)).size > 2 * 1024 * 1024) {
                    throw new Error('Use the Zephyr CLI for lock files over 2 MiB.');
                }
                lockText = new TextDecoder('utf-8', { fatal: true }).decode(await vscode.workspace.fs.readFile(file));
            }

            if (document.isClosed || document !== vscode.window.activeTextEditor?.document ||
                document.version !== textDocument.version || this.client() !== client) {
                throw new Error('The editor changed. Select the intended buffer and try again.');
            }

            const result = await client.sendRequest<Review | Cleared>('zephyr/reviewContracts',
                { textDocument, action, lockText });
            if (this.client() !== client) {
                throw new Error('The server restarted during review. Check the pin before editing.');
            }
            if (result.lockText === null) {
                this.pinned.delete(result.scope);
            } else {
                this.pinned.set(result.scope, result);
            }
            this.refresh();
            return true;
        } catch (error: unknown) {
            this.output.error(String(error));
            void vscode.window.showErrorMessage('Zephyr contract review failed. ' + String(error));
            return false;
        }
    }
}
