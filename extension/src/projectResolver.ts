import { execFile } from 'child_process';
import * as fs from 'fs';
import * as path from 'path';

/**
 * Turns a `@project` reference into the assembly it produces: asks MSBuild where the output goes,
 * builds the project (unless told not to), and returns the DLL. The command-line tool does the same
 * in `cli/LinqRunner.Cli/ProjectResolver.cs`; keep the two in step.
 */
export interface ProjectOptions {
    /** Build before returning. Completion passes false so typing never starts a build. */
    build: boolean;
    dotnetPath: string;
    /** Newest .NET major the runner can load, used to choose among a project's target frameworks. */
    maxFrameworkMajor: number;
    log?: (message: string) => void;
    signal?: AbortSignal;
}

interface Evaluation {
    targetPath: string;
    buildArguments: string[];
    properties: string[];
}

// project file + arguments + the file's timestamp -> where its output goes. Asking MSBuild takes
// about half a second, which is too slow to repeat for every completion request.
const evaluations = new Map<string, Evaluation>();

export async function resolveProject(
    project: { path: string; args: string[] },
    options: ProjectOptions,
): Promise<string> {
    const file = findProjectFile(project.path);
    const key = JSON.stringify([file, project.args, fs.statSync(file).mtimeMs, options.maxFrameworkMajor]);
    let evaluation = evaluations.get(key);
    if (!evaluation) {
        evaluation = await evaluateProject(file, project.args, options);
        evaluations.set(key, evaluation);
    }

    if (options.build && isLocked(evaluation.targetPath)) {
        // The application is running from its build output, so a normal build could not replace those
        // files. Build to a folder of this tool's own instead and leave the running application alone.
        const privateOutput = `${path.join(path.dirname(file), 'obj', 'linqrunner').replace(/\\/g, '/')}/`;
        const properties = [...evaluation.properties, `-p:OutDir=${privateOutput}`];
        evaluation = {
            targetPath: (await readOutput(file, properties, options)).targetPath,
            buildArguments: [...evaluation.buildArguments, `-p:OutDir=${privateOutput}`],
            properties,
        };
        options.log?.(`${path.basename(file)} is running and holds its build output, so it is built to ${privateOutput} instead.`);
    }

    if (options.build) {
        options.log?.(`Building ${file} ${evaluation.buildArguments.join(' ')}`.trimEnd());
        const { code, output } = await run(
            ['build', file, '-nologo', '-v:q', '-clp:NoSummary', ...evaluation.buildArguments], options);
        if (code !== 0) {
            throw new Error(`Build failed: ${file}\n${output.trim()}`);
        }
    }

    if (options.build && !fs.existsSync(evaluation.targetPath)) {
        throw new Error(`${path.basename(file)} has not been built: ${evaluation.targetPath} does not exist.`);
    }
    return evaluation.targetPath;
}

async function evaluateProject(file: string, args: string[], options: ProjectOptions): Promise<Evaluation> {
    let properties = msbuildProperties(args);
    const buildArguments = [...args];
    let { targetPath, frameworks } = await readOutput(file, properties, options);
    if (!targetPath && frameworks.length > 0) {
        // A multi-targeted project has one output per framework. Use the newest the runner can load.
        const framework = pickFramework(frameworks, options.maxFrameworkMajor);
        if (!framework) {
            throw new Error(
                `${path.basename(file)} targets ${frameworks.join(', ')}, none of which runs on .NET ${options.maxFrameworkMajor}. ` +
                "Choose one with '-f <framework>'.");
        }
        properties = [...properties, `-p:TargetFramework=${framework}`];
        buildArguments.push('-f', framework);
        ({ targetPath } = await readOutput(file, properties, options));
    }

    if (!targetPath) {
        throw new Error(`Could not determine the output assembly of ${file}.`);
    }
    if (!/\.dll$/i.test(targetPath)) {
        throw new Error(`${path.basename(file)} produces '${path.basename(targetPath)}', which is not a .NET assembly a script can load.`);
    }
    return { targetPath, buildArguments, properties };
}

/** A loaded assembly cannot be opened for writing on Windows; elsewhere this is always false. */
function isLocked(file: string): boolean {
    try {
        fs.closeSync(fs.openSync(file, 'r+'));
        return false;
    } catch (error) {
        return ['EBUSY', 'EPERM'].includes((error as NodeJS.ErrnoException).code ?? '');
    }
}

function findProjectFile(target: string): string {
    let stat: fs.Stats | undefined;
    try {
        stat = fs.statSync(target);
    } catch {
        throw new Error(`Project not found: ${target}`);
    }
    if (stat.isFile()) {
        return target;
    }

    const candidates = fs.readdirSync(target).filter(name => /\.[a-z]*proj$/i.test(name));
    if (candidates.length === 1) {
        return path.join(target, candidates[0]);
    }
    throw new Error(candidates.length === 0
        ? `No project file in ${target}.`
        : `Several project files in ${target}; name one: ${candidates.join(', ')}.`);
}

/** The `dotnet build` arguments that change where the output goes, as MSBuild properties. */
export function msbuildProperties(args: readonly string[]): string[] {
    const properties: string[] = [];
    const named: [string, string, string][] = [
        ['-c', '--configuration', 'Configuration'], ['-f', '--framework', 'TargetFramework'],
        ['-r', '--runtime', 'RuntimeIdentifier'], ['-a', '--arch', 'Platform'],
    ];
    for (let i = 0; i < args.length; i++) {
        const argument = args[i];
        const option = named.find(([short, long]) => argument === short || argument === long || argument.startsWith(`${long}=`));
        if (option) {
            const inlineValue = argument.startsWith(`${option[1]}=`) ? argument.slice(option[1].length + 1) : undefined;
            if (inlineValue === undefined && i + 1 >= args.length) {
                throw new Error(`@project: '${argument}' needs a value.`);
            }
            properties.push(`-p:${option[2]}=${inlineValue ?? args[++i]}`);
        } else if (/^(?:-p:|\/p:|--property:)/i.test(argument)) {
            properties.push(argument);
        }
    }
    return properties;
}

export function pickFramework(frameworks: readonly string[], maxMajor: number): string | undefined {
    return frameworks
        .map(name => ({ name, version: /^net(\d+)\.(\d+)/i.exec(name) }))
        .filter(item => item.version && Number(item.version[1]) >= 5 && Number(item.version[1]) <= maxMajor)
        .sort((left, right) => Number(right.version![1]) - Number(left.version![1]) || Number(right.version![2]) - Number(left.version![2]))
        .map(item => item.name)[0];
}

async function readOutput(
    file: string,
    properties: string[],
    options: ProjectOptions,
): Promise<{ targetPath: string; frameworks: string[] }> {
    const { code, output } = await run(
        ['msbuild', file, '-nologo', '-getProperty:TargetPath', '-getProperty:TargetFrameworks', ...properties], options);
    if (code !== 0) {
        throw new Error(`Could not read ${file}:\n${output.trim()}`);
    }
    try {
        const values = JSON.parse(output).Properties;
        return {
            targetPath: String(values.TargetPath ?? ''),
            frameworks: String(values.TargetFrameworks ?? '').split(';').map(item => item.trim()).filter(Boolean),
        };
    } catch {
        throw new Error(`Could not read the output path of ${file}. The .NET SDK 8 or newer is required.\n${output.trim()}`);
    }
}

function run(args: string[], options: ProjectOptions): Promise<{ code: number; output: string }> {
    return new Promise((resolve, reject) => {
        execFile(options.dotnetPath, args, {
            // Keep the build's messages in one language.
            env: { ...process.env, DOTNET_CLI_UI_LANGUAGE: 'en', DOTNET_NOLOGO: '1' },
            maxBuffer: 32 * 1024 * 1024,
            windowsHide: true,
            signal: options.signal,
        }, (error, stdout, stderr) => {
            if (error && (error as NodeJS.ErrnoException).code === 'ENOENT') {
                reject(new Error(`'${options.dotnetPath}' was not found. @project needs the .NET SDK.`));
            } else if (error && error.name === 'AbortError') {
                reject(new Error('Cancelled.'));
            } else {
                const code = error ? (typeof (error as { code?: unknown }).code === 'number' ? (error as { code: number }).code : 1) : 0;
                resolve({ code, output: stdout.length > 0 ? stdout : stderr });
            }
        });
    });
}
