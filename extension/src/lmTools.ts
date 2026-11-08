import { randomUUID } from 'crypto';
import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { CollectionCell, writeCollection } from './collectionModel';
import { collectionType } from './collectionNotebook';
import { StatefulCell, writeNotebook } from './notebookModel';
import { ProfileManager } from './profiles';
import { ExecuteResult, ResultNode, SqlCommandInfo } from './runnerClient';
import { statefulType } from './statefulNotebook';

export type ScriptExecutor = (
    source: string,
    profileName: string | undefined,
    token: vscode.CancellationToken,
) => Promise<{ result: ExecuteResult; profileName?: string; warnings: string[] }>;

/**
 * Language model tool that gives Copilot the `.linq`/`.csx`/`.linqc`/`.linqnb` format guide
 * plus the live, secret-free list of Another LINQ Tool profiles, reusing {@link ProfileManager}.
 */
class LinqProfilesTool implements vscode.LanguageModelTool<Record<string, never>> {
    constructor(
        private readonly profiles: ProfileManager,
        private readonly instructionsPath: string,
    ) {}

    async invoke(
        _options: vscode.LanguageModelToolInvocationOptions<Record<string, never>>,
        _token: vscode.CancellationToken,
    ): Promise<vscode.LanguageModelToolResult> {
        const guide = this.readGuide();
        const profiles = await this.profiles.describeProfiles();
        const active = this.profiles.getActiveName() ?? null;
        const profilesJson = JSON.stringify({ activeProfile: active, profiles }, null, 2);

        const summary = profiles.length === 0
            ? 'No Another LINQ Tool profiles are configured. Scripts run with only the default imports and no database.'
            : `${profiles.length} profile(s) configured. Active profile: ${active ?? 'none'}.`;

        return new vscode.LanguageModelToolResult([
            new vscode.LanguageModelTextPart(guide),
            new vscode.LanguageModelTextPart(`\n\n## Available profiles\n\n${summary}\n\n\`\`\`json\n${profilesJson}\n\`\`\``),
        ]);
    }

    private readGuide(): string {
        try {
            return fs.readFileSync(this.instructionsPath, 'utf8');
        } catch {
            return 'Another LINQ Tool `.linq`/`.csx` files run C# via Roslyn scripting. See the extension documentation for the format.';
        }
    }
}

interface RunScriptInput {
    source: string;
    profile?: string;
}

/** Runs a `.linq`-style script and returns a compact text rendering of the result for the model. */
class RunScriptTool implements vscode.LanguageModelTool<RunScriptInput> {
    constructor(private readonly execute: ScriptExecutor) {}

    prepareInvocation(
        options: vscode.LanguageModelToolInvocationPrepareOptions<RunScriptInput>,
    ): vscode.PreparedToolInvocation {
        const profile = options.input.profile?.trim();
        return {
            invocationMessage: 'Running C# script with Another LINQ Tool',
            confirmationMessages: {
                title: 'Run C# script?',
                message: new vscode.MarkdownString(
                    `Run this script${profile ? ` with profile **${profile}**` : ' with the active profile'}? `
                    + 'It executes on your machine and can read or change the profile\'s database.\n\n'
                    + '```csharp\n' + options.input.source + '\n```',
                ),
            },
        };
    }

    async invoke(
        options: vscode.LanguageModelToolInvocationOptions<RunScriptInput>,
        token: vscode.CancellationToken,
    ): Promise<vscode.LanguageModelToolResult> {
        const { source, profile } = options.input;
        if (!source?.trim()) {
            return text('No script source was provided.');
        }
        try {
            const run = await this.execute(source, profile, token);
            return text(formatResult(run.result, run.profileName, run.warnings));
        } catch (err) {
            if (token.isCancellationRequested) {
                return text('The script run was cancelled.');
            }
            return text(`The script could not be run: ${err instanceof Error ? err.message : String(err)}`);
        }
    }
}

interface CreateFileInput {
    kind: 'collection' | 'notebook' | 'script';
    path?: string;
    profile?: string;
    namespaces?: string[];
    prelude?: string;
    cells?: { type?: 'code' | 'markdown'; source: string }[];
}

const extensions: Record<CreateFileInput['kind'], string> = { collection: '.linqc', notebook: '.linqnb', script: '.linq' };
const defaultNames: Record<CreateFileInput['kind'], string> = { collection: 'Queries', notebook: 'Notebook', script: 'Script' };

/** Writes a valid `.linqc`, `.linqnb`, or `.linq` file from plain cells and opens it, so the model never hand-writes XML. */
class CreateFileTool implements vscode.LanguageModelTool<CreateFileInput> {
    prepareInvocation(
        options: vscode.LanguageModelToolInvocationPrepareOptions<CreateFileInput>,
    ): vscode.PreparedToolInvocation {
        return { invocationMessage: `Creating Another LINQ Tool ${options.input.kind ?? 'file'}` };
    }

    async invoke(
        options: vscode.LanguageModelToolInvocationOptions<CreateFileInput>,
        _token: vscode.CancellationToken,
    ): Promise<vscode.LanguageModelToolResult> {
        const input = options.input;
        if (!extensions[input.kind]) {
            return text('kind must be "collection", "notebook", or "script".');
        }
        const folder = vscode.workspace.workspaceFolders?.[0]?.uri;
        if (!folder) {
            return text('Open a workspace folder first; the file is created inside it.');
        }
        let target: vscode.Uri;
        try {
            target = await resolveTarget(folder, input);
        } catch (err) {
            return text(err instanceof Error ? err.message : String(err));
        }

        const content = buildContent(input);
        await vscode.workspace.fs.writeFile(target, Buffer.from(content, 'utf8'));
        if (input.kind === 'script') {
            await vscode.window.showTextDocument(await vscode.workspace.openTextDocument(target));
        } else {
            await vscode.commands.executeCommand('vscode.openWith', target, input.kind === 'collection' ? collectionType : statefulType);
        }
        const relative = vscode.workspace.asRelativePath(target);
        return text(`Created and opened ${relative}. The user can run cells with Shift+Enter or Run All.`);
    }
}

async function resolveTarget(folder: vscode.Uri, input: CreateFileInput): Promise<vscode.Uri> {
    const extension = extensions[input.kind];
    if (input.path?.trim()) {
        const requested = input.path.trim();
        if (path.isAbsolute(requested) || requested.split(/[\\/]/).includes('..')) {
            throw new Error('path must be relative to the workspace folder and cannot contain "..".');
        }
        const withExtension = path.extname(requested) ? requested : requested + extension;
        const target = vscode.Uri.joinPath(folder, ...withExtension.split(/[\\/]/));
        if (await exists(target)) {
            throw new Error(`${withExtension} already exists. Choose a different path; existing files are never overwritten.`);
        }
        await vscode.workspace.fs.createDirectory(vscode.Uri.joinPath(target, '..'));
        return target;
    }
    for (let suffix = 1; ; suffix++) {
        const name = `${defaultNames[input.kind]}${suffix === 1 ? '' : ` ${suffix}`}${extension}`;
        const target = vscode.Uri.joinPath(folder, name);
        if (!await exists(target)) {
            return target;
        }
    }
}

async function exists(uri: vscode.Uri): Promise<boolean> {
    try {
        await vscode.workspace.fs.stat(uri);
        return true;
    } catch {
        return false;
    }
}

function buildContent(input: CreateFileInput): string {
    const namespaces = (input.namespaces ?? []).map(name => name.trim()).filter(Boolean);
    const cells = (input.cells ?? []).filter(cell => typeof cell?.source === 'string');
    const profile = input.profile?.trim() ?? '';

    if (input.kind === 'collection') {
        const scripts: CollectionCell[] = cells.map(cell => ({
            id: randomUUID(), role: cell.type === 'markdown' ? 'markdown' : 'script', source: cell.source,
        }));
        return writeCollection({
            profile,
            namespaces: [],
            namespaceSource: (namespaces.length ? namespaces : ['System.Text']).map(name => `@namespace ${name}`).join('\n'),
            outputLocation: 'inline',
            cells: [{ id: randomUUID(), role: 'prelude', source: input.prelude ?? '' }, ...scripts],
        });
    }

    if (input.kind === 'notebook') {
        const notebookCells: StatefulCell[] = [];
        if (namespaces.length) {
            notebookCells.push({ id: randomUUID(), language: 'csharp', source: namespaces.map(name => `@namespace ${name}`).join('\n') });
        }
        if (input.prelude?.trim()) {
            notebookCells.push({ id: randomUUID(), language: 'csharp', source: input.prelude });
        }
        for (const cell of cells) {
            notebookCells.push({ id: randomUUID(), language: cell.type === 'markdown' ? 'markdown' : 'csharp', source: cell.source });
        }
        return writeNotebook({ profile, cells: notebookCells });
    }

    const header = [
        ...(profile ? [`@profile ${profile}`] : []),
        ...namespaces.map(name => `@namespace ${name}`),
    ];
    const body = [input.prelude, ...cells.filter(cell => cell.type !== 'markdown').map(cell => cell.source)]
        .filter((part): part is string => Boolean(part?.trim()))
        .join('\n\n');
    return (header.length ? header.join('\n') + '\n\n' : '') + body + '\n';
}

const maxRows = 50;
const maxChars = 20000;

function formatResult(result: ExecuteResult, profileName: string | undefined, warnings: string[]): string {
    const lines: string[] = [`Status: ${result.status} (${result.elapsedMs} ms, profile: ${profileName ?? 'none'})`];
    for (const warning of warnings) {
        lines.push(`Warning: ${warning}`);
    }
    for (const diagnostic of result.diagnostics ?? []) {
        lines.push(`${diagnostic.severity} ${diagnostic.id} at line ${diagnostic.line + 1}, col ${diagnostic.character + 1}: ${diagnostic.message}`);
    }
    for (let error = result.error; error; error = error.inner) {
        lines.push(`${error === result.error ? 'Error' : 'Inner error'}: ${error.type}: ${error.message}`);
    }
    if (result.value) {
        lines.push('', 'Result:', renderNode(result.value, 0));
    }
    for (const dump of result.dumps ?? []) {
        lines.push('', `Dump${dump.label ? ` "${dump.label}"` : ''}:`, renderNode(dump.value, 0));
    }
    if (result.output) {
        lines.push('', 'Console output:', result.output + (result.outputTruncated ? '\n(truncated)' : ''));
    }
    const sql = [...(result.sqlCommands ?? []), ...(result.dumps ?? []).flatMap(dump => dump.sqlCommands ?? [])];
    if (sql.length) {
        lines.push('', 'SQL:', ...sql.map(renderSql));
    }
    const rendered = lines.join('\n');
    return rendered.length > maxChars ? rendered.slice(0, maxChars) + '\n…(output truncated)' : rendered;
}

function renderNode(node: ResultNode, depth: number): string {
    const indent = '  '.repeat(depth);
    switch (node.kind) {
        case 'null':
            return `${indent}null`;
        case 'scalar':
            return `${indent}${node.text ?? ''}${node.typeName ? ` (${node.typeName})` : ''}`;
        case 'object': {
            if (depth > 3) {
                return `${indent}${node.typeName ?? 'object'} {…}`;
            }
            const props = (node.properties ?? []).map(prop => prop.node
                ? `${indent}  ${prop.name}:\n${renderNode(prop.node, depth + 2)}`
                : `${indent}  ${prop.name}: ${prop.value ?? 'null'}`);
            return [`${indent}${node.typeName ?? 'object'}`, ...props].join('\n');
        }
        case 'table': {
            const columns = node.columns ?? [];
            const rows = node.rows ?? [];
            const shown = rows.slice(0, maxRows).map(row => row.map(value => (value ?? 'null').replace(/\s+/g, ' ')).join(' | '));
            const total = node.rowCount ?? rows.length;
            const more = total > shown.length || node.truncated ? [`${indent}(${total}${node.truncated ? '+' : ''} rows, showing ${shown.length})`] : [];
            return [
                `${indent}${node.typeName ?? 'table'} — ${total}${node.truncated ? '+' : ''} row(s)`,
                ...(columns.length ? [`${indent}${columns.join(' | ')}`] : []),
                ...shown.map(row => indent + row),
                ...more,
            ].join('\n');
        }
    }
    return `${indent}${node.text ?? ''}`;
}

function renderSql(command: SqlCommandInfo): string {
    const params = (command.parameters ?? []).map(param => `${param.name}=${param.value ?? 'null'}`).join(', ');
    const status = command.succeeded === false ? ` FAILED: ${command.error ?? ''}` : '';
    return `-- #${command.order}${command.elapsedMs !== undefined ? ` (${command.elapsedMs} ms)` : ''}${params ? ` [${params}]` : ''}${status}\n${command.text}`;
}

function text(value: string): vscode.LanguageModelToolResult {
    return new vscode.LanguageModelToolResult([new vscode.LanguageModelTextPart(value)]);
}

export function registerLanguageModelTools(
    context: vscode.ExtensionContext,
    profiles: ProfileManager,
    execute: ScriptExecutor,
): void {
    if (!vscode.lm?.registerTool) {
        return;
    }
    const instructionsPath = path.join(context.extensionPath, 'instructions', 'linq-csx.md');
    context.subscriptions.push(
        vscode.lm.registerTool('another-linq-tool_getProfiles', new LinqProfilesTool(profiles, instructionsPath)),
        vscode.lm.registerTool('another-linq-tool_runScript', new RunScriptTool(execute)),
        vscode.lm.registerTool('another-linq-tool_createFile', new CreateFileTool()),
    );
}
