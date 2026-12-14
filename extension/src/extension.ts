import * as fs from 'fs';
import { createHash } from 'crypto';
import * as path from 'path';
import * as vscode from 'vscode';
import { ExecuteResult, RunnerClient } from './runnerClient';
import { ResultPanel } from './resultPanel';
import { ProfileManager, ResolvedProfile } from './profiles';
import { applyInlineProfile, findProfileFile, headerNamespaces, INLINE_DIRECTIVES, parseScriptHeader, profileSetup } from './inlineProfile';
import { resolveProject } from './projectResolver';
import { ConfigPanel } from './configPanel';
import { resolveManagedRunner, selectRunnerFramework } from './runtimeManager';
import { registerLanguageModelTools } from './lmTools';
import { CollectionNotebook, collectionOptions, collectionPrelude, collectionType } from './collectionNotebook';
import { StatefulNotebook, statefulType } from './statefulNotebook';

let collections: CollectionNotebook | undefined;
let client: RunnerClient | undefined;
let clientLaunchKey: string | undefined;
let output: vscode.OutputChannel;
let profiles: ProfileManager;
let statusBar: vscode.StatusBarItem;

export async function activate(context: vscode.ExtensionContext): Promise<void> {
    output = vscode.window.createOutputChannel('Another LINQ Tool');
    context.subscriptions.push(output);

    profiles = new ProfileManager(context.globalState, context.secrets);
    try {
        await profiles.migrateLegacyConfiguration();
    } catch (err) {
        const message = err instanceof Error ? err.message : String(err);
        output.appendLine(`Profile migration failed; continuing with current settings: ${message}`);
    }

    statusBar = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Right, 100);
    statusBar.command = 'linqRunner.selectProfile';
    context.subscriptions.push(statusBar);
    updateStatusBar();

    registerLanguageModelTools(context, profiles, (source, profileName, token) =>
        executeScript(context, source, token, profileName));
    collections = new CollectionNotebook(context, profiles, profile => getClient(
        context, profile?.assemblies ?? [], profile?.packages ?? [], profile?.targetFramework,
        profile?.efCoreVersion, profile?.provider, true,
    ));
    context.subscriptions.push(collections);
    context.subscriptions.push(new StatefulNotebook(context, profiles, profile => getClient(
        context, profile?.assemblies ?? [], profile?.packages ?? [], profile?.targetFramework,
        profile?.efCoreVersion, profile?.provider, true,
    )));

    context.subscriptions.push(
        vscode.commands.registerCommand('linqRunner.runCurrentFile', () => runCurrentFile(context)),
        vscode.commands.registerCommand('linqRunner.debugCurrentFile', () => debugCurrentFile(context)),
        vscode.commands.registerCommand('linqRunner.restartRunner', () => restartRunner()),
        vscode.commands.registerCommand('linqRunner.selectProfile', () => selectProfile()),
        vscode.commands.registerCommand('linqRunner.newLinqFile', (resource?: vscode.Uri) =>
            createLinqFile(resource)),
        vscode.commands.registerCommand('linqRunner.configure', () =>
            ConfigPanel.show(context, profiles, () => updateStatusBar(),
                (assemblies, tf, ef) => discoverContexts(context, assemblies, tf, ef))),
        vscode.commands.registerCommand('linqRunner.openGlobalProfiles', () =>
            ConfigPanel.show(context, profiles, () => updateStatusBar(),
                (assemblies, tf, ef) => discoverContexts(context, assemblies, tf, ef))),
        vscode.workspace.onDidChangeConfiguration((event) => {
            if (event.affectsConfiguration('linqRunner.dotnetPath') || event.affectsConfiguration('linqRunner.runnerPath')) {
                client?.dispose();
                client = undefined;
                clientLaunchKey = undefined;
                output.appendLine('Runner launch configuration changed; the runner will restart on next use.');
            }
        }),
        vscode.languages.registerCompletionItemProvider(
            { language: 'linq-csx' },
            { provideCompletionItems: (document, position, token) => provideCompletionItems(context, document, position, token) },
            '.', '@', ' ',
        ),
    );
}

async function createLinqFile(resource?: vscode.Uri): Promise<void> {
    const extension = '.linq';
    const defaultName = 'Untitled.linq';
    let directory = vscode.workspace.workspaceFolders?.[0]?.uri;
    if (resource) {
        try {
            const stat = await vscode.workspace.fs.stat(resource);
            directory = stat.type === vscode.FileType.Directory
                ? resource
                : vscode.Uri.joinPath(resource, '..');
        } catch {
            directory = vscode.Uri.joinPath(resource, '..');
        }
    }

    const baseName = path.basename(defaultName, extension);
    let untitled: vscode.Uri;
    for (let suffix = 1; ; suffix++) {
        const name = suffix === 1 ? defaultName : `${baseName} ${suffix}${extension}`;
        const prospective = directory
            ? vscode.Uri.joinPath(directory, name)
            : vscode.Uri.parse(`untitled:${name}`);
        untitled = prospective.scheme === 'untitled'
            ? prospective
            : prospective.with({ scheme: 'untitled' });

        const alreadyOpen = vscode.workspace.textDocuments.some(
            (document) => document.uri.toString() === untitled.toString(),
        );
        let alreadyExists = false;
        if (directory) {
            try {
                await vscode.workspace.fs.stat(prospective);
                alreadyExists = true;
            } catch {
                // An unused prospective filename is what we are looking for.
            }
        }
        if (!alreadyOpen && !alreadyExists) {
            break;
        }
    }

    const document = await vscode.workspace.openTextDocument(untitled);
    await vscode.languages.setTextDocumentLanguage(document, 'linq-csx');
    await vscode.window.showTextDocument(document);
}

async function provideCompletionItems(
    context: vscode.ExtensionContext,
    document: vscode.TextDocument,
    position: vscode.Position,
    cancellationToken: vscode.CancellationToken,
): Promise<vscode.CompletionItem[] | undefined> {
    if (vscode.workspace.notebookDocuments.some(notebook => notebook.notebookType === statefulType
        && notebook.getCells().some(cell => cell.document.uri.toString() === document.uri.toString()))) { return undefined; }
    const collection = vscode.workspace.notebookDocuments.find(notebook => notebook.notebookType === collectionType
        && notebook.getCells().some(cell => cell.document.uri.toString() === document.uri.toString()));
    if (collection) {
        const cell = collection.getCells().find(item => item.document.uri.toString() === document.uri.toString())!;
        const profile = await profiles.resolveActive(collection.metadata.profile);
        const prelude = collectionPrelude(cell, profile);
        const namespaceMatch = /^\s*(?:\/\/\s*)?@namespace\s+(.*)$/i.exec(document.lineAt(position.line).text.slice(0, position.character));
        const client = await collections!.client(collection, profile);
        const options = collectionOptions(profile, collection.metadata.namespaces);
        const result = await client.complete(prelude + document.getText(), prelude.length + document.offsetAt(position),
            profile?.assemblies ?? [], options.imports, profile?.packages ?? [], options.db, Boolean(namespaceMatch), cancellationToken);
        return result.items?.map(entry => {
            const item = new vscode.CompletionItem(entry.label, completionKind(entry.kind));
            item.detail = entry.detail;
            if (namespaceMatch) { item.range = directiveValueRange(document, position, namespaceMatch[1]); }
            return item;
        });
    }
    const linePrefix = document.lineAt(position.line).text.slice(0, position.character);
    const profileDirective = /^\s*(?:\/\/\s*)?@profile(?:\s+(.*))?$/i.exec(linePrefix);
    if (profileDirective) {
        const range = directiveValueRange(document, position, profileDirective[1]);
        return profiles.listProfiles().map((name) => {
            const item = new vscode.CompletionItem(name, vscode.CompletionItemKind.Value);
            item.detail = 'Another LINQ Tool profile';
            item.range = range;
            return item;
        });
    }

    const directiveValue = /^\s*(?:\/\/\s*)?@(provider|framework)\s+(.*)$/i.exec(linePrefix);
    if (directiveValue) {
        const values = directiveValue[1].toLowerCase() === 'provider' ? ['sqlite', 'sqlserver'] : ['net10.0', 'net11.0'];
        const range = directiveValueRange(document, position, directiveValue[2]);
        return values.map((value) => {
            const item = new vscode.CompletionItem(value, vscode.CompletionItemKind.Value);
            item.range = range;
            return item;
        });
    }
    // Directives only exist in the header, so `@identifier` further down still gets C# completion.
    const inHeader = document.getText(new vscode.Range(0, 0, position.line, 0))
        .split(/\r?\n/).every((line) => /^\s*(?:$|<|\/\/|@)/.test(line));
    const directiveName = inHeader ? /^\s*(?:\/\/\s*)?@([A-Za-z]*)$/.exec(linePrefix) : null;
    if (directiveName) {
        return ['profile', 'namespace', 'kind', ...INLINE_DIRECTIVES].map((name) => {
            const item = new vscode.CompletionItem(name, vscode.CompletionItemKind.Keyword);
            item.detail = 'Another LINQ Tool directive';
            item.range = directiveValueRange(document, position, directiveName[1]);
            return item;
        });
    }

    const namespaceDirective = /^\s*(?:\/\/\s*)?@namespace(?:\s+(.*))?$/i.exec(linePrefix);
    const xmlNamespace = /^\s*<Namespace>([^<]*)$/i.exec(linePrefix);
    const parsed = await resolveScriptProfile(document.getText(), scriptBaseDir(document));
    const profile = parsed.profile;
    if (cancellationToken.isCancellationRequested) {
        return undefined;
    }

    const prelude = profile?.prelude?.trim() ? `${profile.prelude}\n\n` : '';
    const source = prelude + parsed.body;
    const sourcePosition = prelude.length + document.offsetAt(position);
    const runnerClient = await getClient(
        context,
        profile?.assemblies ?? [],
        profile?.packages ?? [],
        profile?.targetFramework,
        profile?.efCoreVersion,
        profile?.provider,
    );
    const result = await runnerClient.complete(
        source,
        sourcePosition,
        profile?.assemblies ?? [],
        profile?.imports ?? [],
        profile?.packages ?? [],
        {
            context: profile?.context,
            provider: profile?.provider,
            contextFactoryType: profile?.contextFactoryType,
            contextFactoryMethod: profile?.contextFactoryMethod,
            efCoreVersion: profile?.efCoreVersion,
            appSettings: profile?.appSettings,
            services: profile?.services,
            host: profile?.host,
            environment: profile?.environment,
            contentRoot: profile?.contentRoot,
        },
        Boolean(namespaceDirective || xmlNamespace),
        cancellationToken,
    );
    if (result.error) {
        output.appendLine(`Completion failed: ${result.error}`);
        return undefined;
    }

    const namespaceMatch = namespaceDirective ?? xmlNamespace;
    const range = namespaceMatch
        ? directiveValueRange(document, position, namespaceMatch[1])
        : document.getWordRangeAtPosition(position);
    return result.items.map((entry) => {
        const item = new vscode.CompletionItem(entry.label, completionKind(entry.kind));
        item.detail = entry.detail;
        if (range) {
            item.range = range;
        }
        return item;
    });
}

function directiveValueRange(
    document: vscode.TextDocument,
    position: vscode.Position,
    value: string | undefined,
): vscode.Range {
    const length = value?.length ?? 0;
    return new vscode.Range(position.translate(0, -length), position);
}

function completionKind(kind: string): vscode.CompletionItemKind {
    switch (kind) {
        case 'namespace': return vscode.CompletionItemKind.Module;
        case 'interface': return vscode.CompletionItemKind.Interface;
        case 'enum': return vscode.CompletionItemKind.Enum;
        case 'struct': return vscode.CompletionItemKind.Struct;
        case 'class': return vscode.CompletionItemKind.Class;
        case 'method': return vscode.CompletionItemKind.Method;
        case 'property': return vscode.CompletionItemKind.Property;
        case 'field': return vscode.CompletionItemKind.Field;
        case 'event': return vscode.CompletionItemKind.Event;
        case 'variable': return vscode.CompletionItemKind.Variable;
        default: return vscode.CompletionItemKind.Value;
    }
}

export function deactivate(): void {
    client?.dispose();
    client = undefined;
    clientLaunchKey = undefined;
}

function updateStatusBar(): void {
    const active = profiles.getActiveName();
    statusBar.text = active ? `$(database) Another LINQ Tool: ${active}` : '$(database) Another LINQ Tool: no profile';
    statusBar.tooltip = 'Select the active Another LINQ Tool profile';
    statusBar.show();
}

async function selectProfile(): Promise<void> {
    const names = profiles.listProfiles();
    if (names.length === 0) {
        vscode.window.showInformationMessage(
            'Another LINQ Tool: no profiles found. Run "LINQ: Configure Profiles" to define profiles for all VS Code instances.',
        );
        return;
    }

    const active = profiles.getActiveName();
    const picked = await vscode.window.showQuickPick(
        names.map((name) => ({ label: name, description: name === active ? '(active)' : undefined })),
        { placeHolder: 'Select the active Another LINQ Tool profile' },
    );
    if (picked) {
        await profiles.setActive(picked.label);
        updateStatusBar();
    }
}
async function getClient(
    context: vscode.ExtensionContext,
    assemblies: readonly string[],
    packages: readonly string[],
    targetFramework?: 'net10.0' | 'net11.0',
    efCoreVersion?: string,
    provider?: string,
    isolated = false,
): Promise<RunnerClient> {
    const config = vscode.workspace.getConfiguration('linqRunner');
    const dotnetPath = config.get<string>('dotnetPath', 'dotnet');
    const configuredRunner = config.get<string>('runnerPath', '');
    const launch = configuredRunner
        ? resolveCustomRunnerLaunch(configuredRunner, dotnetPath)
        : await resolveManagedRunner(
            context,
            selectRunnerFramework(assemblies, targetFramework),
            (message) => output.appendLine(message),
        );
    if (isolated) {
        prepareRunnerLaunch(launch);
        return new RunnerClient(launch.executable, launch.args, message => output.appendLine(message),
            vscode.workspace.workspaceFolders?.[0]?.uri.fsPath, launch.environment);
    }
    const dependencyKey = fingerprintAssemblies(assemblies);
    const launchKey = JSON.stringify([
        launch.executable,
        ...launch.args,
        'framework' in launch ? launch.framework : 'custom',
        dependencyKey,
        [...packages].map((item) => item.trim().toLowerCase()).sort(),
        efCoreVersion?.trim().toLowerCase() ?? 'auto',
        provider?.trim().toLowerCase() ?? '',
    ]);
    if (client && clientLaunchKey === launchKey) {
        return client;
    }

    client?.dispose();
    prepareRunnerLaunch(launch);
    const cwd = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;

    output.appendLine(`Using ${'framework' in launch ? launch.framework : 'custom'} runner.`);
    client = new RunnerClient(
        launch.executable,
        launch.args,
        (message) => output.appendLine(message),
        cwd,
        launch.environment,
    );
    clientLaunchKey = launchKey;
    context.subscriptions.push({ dispose: () => client?.dispose() });
    return client;
}

/** Loads the given DLLs in the runner and returns the DbContext subclasses found in them. */
async function discoverContexts(
    context: vscode.ExtensionContext,
    assemblies: string[],
    targetFramework?: 'net10.0' | 'net11.0',
    efCoreVersion?: string,
): Promise<{ contexts: string[]; error?: string }> {
    const runnerClient = await getClient(context, assemblies, [], targetFramework, efCoreVersion);
    return runnerClient.discoverContexts(assemblies);
}

/** Folder that relative paths in a script's directives resolve against. */
function scriptBaseDir(document?: vscode.TextDocument): string | undefined {
    return document?.uri.scheme === 'file'
        ? path.dirname(document.uri.fsPath)
        : vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
}

/**
 * Resolves the profile a script runs with, the way the command-line tool does. A profile file
 * (`.linqrunner/<name>.linq` in the script's folder or one above it; `default` when the script names
 * none) or else a saved profile is the base, and the script's own directives are layered on top. A
 * script that only has its own directives runs with exactly those, ignoring the active profile.
 * `@project` references are built when `build` is set, and their output is referenced either way.
 */
async function resolveScriptProfile(
    text: string,
    baseDir: string | undefined,
    profileOverride?: string,
    build = false,
    cancellationToken?: vscode.CancellationToken,
): Promise<{ profile?: ResolvedProfile; profileName?: string; body: string; errors: string[] }> {
    const header = parseScriptHeader(text);
    const errors = [...header.errors];
    const profileName = profileOverride?.trim() || header.profileName;
    const profileFile = baseDir ? findProfileFile(profileName ?? 'default', baseDir) : undefined;
    let base: ResolvedProfile | undefined;
    if (profileFile) {
        const fileText = fs.readFileSync(profileFile.file, 'utf8');
        const fileHeader = parseScriptHeader(fileText);
        errors.push(...fileHeader.errors);
        base = {
            ...applyInlineProfile(undefined, fileHeader.inline ?? { assemblies: [], packages: [], appSettings: [], services: [] }, profileFile.baseDir),
            name: profileName ?? 'default',
            imports: headerNamespaces(fileText),
            prelude: profileSetup(fileHeader.body),
        };
    } else if (profileName || !header.inline) {
        base = await profiles.resolveActive(profileName);
    }

    let profile = header.inline ? applyInlineProfile(base, header.inline, baseDir) : base;
    if (profile && errors.length === 0 && (profile.projects?.length || profile.host)) {
        try {
            profile = await resolveProjects(profile, build, cancellationToken);
        } catch (err) {
            errors.push(err instanceof Error ? err.message : String(err));
        }
    }
    return { profile, profileName, body: header.body, errors };
}

/** Adds the output of the profile's `@project` references to its assemblies and settles the content root. */
async function resolveProjects(
    profile: ResolvedProfile,
    build: boolean,
    cancellationToken?: vscode.CancellationToken,
): Promise<ResolvedProfile> {
    const abort = new AbortController();
    const subscription = cancellationToken?.onCancellationRequested(() => abort.abort());
    const projects = profile.projects ?? [];
    const outputs: string[] = [];
    try {
        for (const project of projects) {
            outputs.push(await resolveProject(project, {
                build,
                dotnetPath: vscode.workspace.getConfiguration('linqRunner').get<string>('dotnetPath', 'dotnet'),
                maxFrameworkMajor: profile.targetFramework ? Number(/\d+/.exec(profile.targetFramework)![0]) : 10,
                log: message => output.appendLine(message),
                signal: abort.signal,
            }));
        }
    } finally {
        subscription?.dispose();
    }

    const built = outputs.filter(file => fs.existsSync(file));
    const assemblies = [...new Set([...built, ...profile.assemblies])];
    // Under @host the application runs from its project folder, as with `dotnet run`; without a
    // project, from the folder of its first assembly.
    const firstProject = projects[0]?.path;
    const contentRoot = firstProject
        ? (fs.statSync(firstProject).isDirectory() ? firstProject : path.dirname(firstProject))
        : assemblies.length > 0 ? path.dirname(assemblies[0]) : undefined;
    return {
        ...profile,
        assemblies,
        missing: [...profile.missing, ...outputs.filter(file => !built.includes(file))],
        contentRoot,
    };
}

function fingerprintAssemblies(assemblies: readonly string[]): (string | number)[][] {
    const paths = new Set<string>();
    for (const assembly of assemblies) {
        const fullPath = path.resolve(assembly);
        paths.add(fullPath);

        const depsFile = fullPath.replace(/\.dll$/i, '.deps.json');
        if (fs.existsSync(depsFile)) {
            paths.add(depsFile);
        }

        const directory = path.dirname(fullPath);
        try {
            for (const sibling of fs.readdirSync(directory)) {
                if (/^Microsoft\.EntityFrameworkCore.*\.dll$/i.test(sibling)) {
                    paths.add(path.join(directory, sibling));
                }
            }
        } catch {
            // The primary path's missing-file fingerprint below will still force a safe relaunch.
        }
    }

    return [...paths].map((file) => {
        const identity = process.platform === 'win32' ? file.toLowerCase() : file;
        try {
            const stat = fs.statSync(file);
            return [identity, stat.size, stat.mtimeMs];
        } catch {
            return [identity, 0, 0];
        }
    }).sort((left, right) => String(left[0]).localeCompare(String(right[0])));
}

interface RunnerLaunch {
    executable: string;
    args: string[];
    runnerPath: string;
    bundled: boolean;
    environment?: NodeJS.ProcessEnv;
}

function prepareRunnerLaunch(launch: RunnerLaunch): void {
    if (!fs.existsSync(launch.runnerPath)) {
        const source = launch.bundled ? 'bundled runner' : 'configured runner';
        throw new Error(`${source} not found at ${launch.runnerPath}. ${launch.bundled ? 'Reinstall the extension or configure Another LINQ Tool: Runner Path.' : 'Check Another LINQ Tool: Runner Path.'}`);
    }
}

function resolveCustomRunnerLaunch(configured: string, dotnetPath: string): RunnerLaunch {
    return path.extname(configured).toLowerCase() === '.dll'
        ? { executable: dotnetPath, args: [configured], runnerPath: configured, bundled: false }
        : { executable: configured, args: [], runnerPath: configured, bundled: false };
}

async function runCurrentFile(context: vscode.ExtensionContext): Promise<void> {
    const editor = vscode.window.activeTextEditor;
    if (!editor) {
        vscode.window.showWarningMessage('Another LINQ Tool: no active editor.');
        return;
    }

    const title = path.basename(editor.document.fileName);

    await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: 'Running script…', cancellable: true },
        async (_progress, cancellationToken) => {
            try {
                const { result } = await executeScript(
                    context, editor.document.getText(), cancellationToken, undefined, scriptBaseDir(editor.document));
                ResultPanel.show(result, title);
            } catch (err) {
                if (cancellationToken.isCancellationRequested) {
                    ResultPanel.show({ status: 'cancelled', elapsedMs: 0 }, title);
                    return;
                }
                const message = err instanceof Error ? err.message : String(err);
                output.appendLine(`Execution failed: ${message}`);
                vscode.window.showErrorMessage(`Another LINQ Tool: execution failed. ${message}`);
            }
        },
    );
}

/**
 * Runs `.linq`/`.csx` text with its `@profile` (or the active profile) on the shared runner.
 * Used by Shift+Enter and by the Copilot run tool, so both behave identically.
 */
async function executeScript(
    context: vscode.ExtensionContext,
    text: string,
    cancellationToken?: vscode.CancellationToken,
    profileOverride?: string,
    baseDir: string | undefined = scriptBaseDir(),
): Promise<{ result: ExecuteResult; profileName?: string; warnings: string[] }> {
    const rowLimit = vscode.workspace.getConfiguration('linqRunner').get<number>('rowLimit', 1000);
    const parsed = await resolveScriptProfile(text, baseDir, profileOverride, true, cancellationToken);
    if (parsed.errors.length > 0) {
        throw new Error(parsed.errors.join(' '));
    }
    const { profile, profileName } = parsed;
    const warnings: string[] = [];
    if (profileName && profile?.name !== profileName) {
        const warning = `Profile "${profileName}" was not found. Using "${profile?.name ?? 'no profile'}".`;
        warnings.push(warning);
        vscode.window.showWarningMessage(`Another LINQ Tool: ${warning}`);
    }
    const source = [profile?.prelude, parsed.body]
        .filter((part): part is string => Boolean(part?.trim()))
        .join('\n\n');
    if (profile?.missing.length) {
        const warning = `Profile "${profile.name}" has ${profile.missing.length} missing assembly path(s). Build the referenced project(s).`;
        warnings.push(warning);
        output.appendLine(
            `Profile "${profile.name}": ${profile.missing.length} configured assembly path(s) not found:\n  ${profile.missing.join('\n  ')}`,
        );
        vscode.window.showWarningMessage(`Another LINQ Tool: ${warning} See the Another LINQ Tool output for details.`);
    }

    const runnerClient = await getClient(
        context,
        profile?.assemblies ?? [],
        profile?.packages ?? [],
        profile?.targetFramework,
        profile?.efCoreVersion,
        profile?.provider,
    );
    const result = await runnerClient.execute(
        source,
        rowLimit,
        profile?.assemblies ?? [],
        profile?.imports ?? [],
        profile?.packages ?? [],
        {
            context: profile?.context,
            provider: profile?.provider,
            connectionString: profile?.connectionString,
            contextFactoryType: profile?.contextFactoryType,
            contextFactoryMethod: profile?.contextFactoryMethod,
            efCoreVersion: profile?.efCoreVersion,
            bypassQueryFilters: profile?.bypassQueryFilters,
            appSettings: profile?.appSettings,
            services: profile?.services,
            host: profile?.host,
            environment: profile?.environment,
            contentRoot: profile?.contentRoot,
        },
        cancellationToken,
    );
    return { result, profileName: profile?.name, warnings };
}

async function debugCurrentFile(context: vscode.ExtensionContext): Promise<void> {
    const editor = vscode.window.activeTextEditor;
    if (!editor) {
        vscode.window.showWarningMessage('Another LINQ Tool: no active editor.');
        return;
    }
    const rowLimit = vscode.workspace.getConfiguration('linqRunner').get<number>('rowLimit', 1000);
    const title = path.basename(editor.document.fileName);
    const documentText = editor.document.getText();
    const { profile, profileName, body, errors } = await resolveScriptProfile(documentText, scriptBaseDir(editor.document), undefined, true);
    if (errors.length > 0) {
        vscode.window.showErrorMessage(`Another LINQ Tool: ${errors.join(' ')}`);
        return;
    }
    if (profileName && profile?.name !== profileName) {
        vscode.window.showWarningMessage(
            `Another LINQ Tool: profile "${profileName}" from the @profile directive was not found. Using "${profile?.name ?? 'no profile'}".`,
        );
    }

    const prelude = profile?.prelude?.trim() ? `${profile.prelude}\n\n` : '';
    const source = prelude + body;
    let debugSession: vscode.DebugSession | undefined;
    try {
        const runnerClient = await getClient(
            context,
            profile?.assemblies ?? [],
            profile?.packages ?? [],
            profile?.targetFramework,
            profile?.efCoreVersion,
            profile?.provider,
        );
        const processId = await runnerClient.processId();
        const started = await vscode.debug.startDebugging(undefined, {
            type: 'coreclr',
            name: `Debug ${title}`,
            request: 'attach',
            processId: String(processId),
            justMyCode: false,
            requireExactSource: false,
        });
        if (!started) {
            throw new Error('The .NET debugger could not attach to the runner.');
        }

        debugSession = vscode.debug.activeDebugSession;
        const result = await vscode.window.withProgress(
            { location: vscode.ProgressLocation.Notification, title: 'Debugging script…', cancellable: true },
            (_progress, cancellationToken) => runnerClient.execute(
                source,
                rowLimit,
                profile?.assemblies ?? [],
                profile?.imports ?? [],
                profile?.packages ?? [],
                {
                    context: profile?.context,
                    provider: profile?.provider,
                    connectionString: profile?.connectionString,
                    contextFactoryType: profile?.contextFactoryType,
                    contextFactoryMethod: profile?.contextFactoryMethod,
                    efCoreVersion: profile?.efCoreVersion,
                    bypassQueryFilters: profile?.bypassQueryFilters,
                    appSettings: profile?.appSettings,
                    services: profile?.services,
                    host: profile?.host,
                    environment: profile?.environment,
                    contentRoot: profile?.contentRoot,
                },
                cancellationToken,
                {
                    sourcePath: editor.document.fileName,
                    sourceOffset: prelude.length,
                    sourceChecksum: createHash('sha256').update(documentText, 'utf8').digest('hex'),
                },
            ),
        );
        ResultPanel.show(result, title);
    } catch (err) {
        const message = err instanceof Error ? err.message : String(err);
        output.appendLine(`Debugging failed: ${message}`);
        vscode.window.showErrorMessage(`Another LINQ Tool: debugging failed. ${message}`);
    } finally {
        if (debugSession?.type === 'coreclr' && debugSession.name === `Debug ${title}`) {
            await vscode.debug.stopDebugging(debugSession);
        }
    }
}

async function restartRunner(): Promise<void> {
    if (!client) {
        return;
    }
    output.appendLine('Restarting runner…');
    await client.restart();
    vscode.window.showInformationMessage('Another LINQ Tool: runner restarted.');
}
