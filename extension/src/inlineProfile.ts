import * as fs from 'fs';
import * as path from 'path';
import type { ProfileTargetFramework, ResolvedProfile } from './profiles';

/** Name shown for a profile built entirely from a script's own directives. */
export const INLINE_PROFILE_NAME = '(script)';

/** Profile settings a script declares for itself with header directives. */
export interface InlineProfile {
    assemblies: string[];
    packages: string[];
    appSettings: string[];
    services: string[];
    /** `@project` references: a project file or folder, and the `dotnet build` arguments after it. */
    projects?: ProjectReference[];
    /** `@host`: take the services from the application's own startup. */
    host?: boolean;
    environment?: string;
    targetFramework?: ProfileTargetFramework;
    efCoreVersion?: string;
    context?: string;
    provider?: string;
    connectionString?: string;
    contextFactoryType?: string;
    contextFactoryMethod?: string;
}

export interface ProjectReference {
    path: string;
    args: string[];
}

export interface ScriptHeader {
    /** Saved profile named by `@profile`. */
    profileName?: string;
    /** Present when the header has at least one profile-building directive. */
    inline?: InlineProfile;
    /** The script with extension-only directives blanked, so offsets and line numbers are unchanged. */
    body: string;
    errors: string[];
}

/** Directives the runner consumes itself; they stay in the body. */
const RUNNER_DIRECTIVES = new Set(['kind', 'query', 'namespace']);

/** Directives that build a profile, with the names used in completion and documentation. */
export const INLINE_DIRECTIVES = [
    'assembly', 'package', 'context', 'provider', 'connection', 'factory',
    'appsettings', 'service', 'framework', 'efcore', 'project', 'host', 'environment',
] as const;

const ALIASES: Record<string, string> = { connectionstring: 'connection' };
const FRAMEWORKS = ['net10.0', 'net11.0'];

/**
 * Reads the directive block at the top of a script: `@profile`, plus the directives that let a
 * script build its own profile. Parsing stops at the first line that is not blank, a comment,
 * a LINQPad `<Query>` header, or a known directive.
 */
export function parseScriptHeader(text: string): ScriptHeader {
    const header: ScriptHeader = { body: text, errors: [] };
    const inline: InlineProfile = { assemblies: [], packages: [], appSettings: [], services: [] };
    let hasInline = false;
    let inQueryHeader = false;
    let offset = 0;
    let body = text;

    for (const lineMatch of text.matchAll(/[^\r\n]*(?:\r\n|\n|$)/g)) {
        const rawLine = lineMatch[0];
        const line = rawLine.replace(/\r?\n$/, '');
        const trimmed = line.trim().replace(/^﻿/, '');

        if (inQueryHeader) {
            inQueryHeader = !/<\/Query\s*>/i.test(trimmed);
        } else if (!trimmed) {
            // Blank lines are allowed within the metadata block.
        } else if (/^<Query\b/i.test(trimmed)) {
            inQueryHeader = !/<\/Query\s*>/i.test(trimmed);
        } else {
            const directive = /^(?:\/\/[ \t]*)?@([A-Za-z]+)[ \t]+(.+?)[ \t]*$/.exec(trimmed);
            const rawName = directive?.[1].toLowerCase() ?? '';
            const name = ALIASES[rawName] ?? rawName;
            const value = directive?.[2].trim() ?? '';
            if (/^(?:\/\/[ \t]*)?@host$/i.test(trimmed)) {
                // @host takes no value.
                body = body.slice(0, offset) + line.replace(/[^\r\n]/g, ' ') + body.slice(offset + line.length);
                hasInline = true;
                inline.host = true;
                offset += rawLine.length;
                continue;
            }
            const known = name === 'profile' || (INLINE_DIRECTIVES as readonly string[]).includes(name);
            if (!directive || !(known || RUNNER_DIRECTIVES.has(name))) {
                if (trimmed.startsWith('//')) {
                    // An ordinary comment may sit above or between directives.
                    offset += rawLine.length;
                    continue;
                }
                break;
            }

            if (known) {
                body = body.slice(0, offset) + line.replace(/[^\r\n]/g, ' ') + body.slice(offset + line.length);
                if (name === 'profile') {
                    header.profileName ??= value;
                } else {
                    hasInline = true;
                    const error = applyDirective(inline, name, value);
                    if (error) {
                        header.errors.push(error);
                    }
                }
            }
        }

        offset += rawLine.length;
        if (rawLine.length === 0) {
            break;
        }
    }

    header.body = body;
    if (hasInline) {
        header.inline = inline;
    }
    return header;
}

function applyDirective(inline: InlineProfile, name: string, value: string): string | undefined {
    switch (name) {
        case 'assembly': inline.assemblies.push(value); break;
        case 'package': inline.packages.push(value); break;
        case 'appsettings': inline.appSettings.push(value); break;
        case 'service': inline.services.push(value); break;
        case 'environment': inline.environment = value; break;
        case 'host': inline.host = true; break;
        case 'project': {
            const tokens = splitArguments(value);
            if (tokens.length === 0 || !tokens[0]) {
                return '@project needs a project file or folder.';
            }
            (inline.projects ??= []).push({ path: tokens[0], args: tokens.slice(1) });
            break;
        }
        case 'context': inline.context = value; break;
        case 'provider': inline.provider = value.toLowerCase(); break;
        case 'connection': inline.connectionString = value; break;
        case 'efcore': inline.efCoreVersion = value; break;
        case 'framework':
            if (!FRAMEWORKS.includes(value.toLowerCase())) {
                return `@framework '${value}' is not supported. Use ${FRAMEWORKS.join(' or ')}.`;
            }
            inline.targetFramework = value.toLowerCase() as ProfileTargetFramework;
            break;
        case 'factory': {
            const separator = value.lastIndexOf('.');
            if (separator <= 0 || separator === value.length - 1) {
                return `@factory '${value}' must be 'Namespace.Type.Method'.`;
            }
            inline.contextFactoryType = value.slice(0, separator);
            inline.contextFactoryMethod = value.slice(separator + 1);
            break;
        }
    }
    return undefined;
}

/** Splits on whitespace; a value with spaces is written in double quotes. */
function splitArguments(value: string): string[] {
    const tokens: string[] = [];
    let current = '';
    let quoted = false;
    let started = false;
    for (const character of value) {
        if (character === '"') {
            quoted = !quoted;
            started = true;
        } else if (/\s/.test(character) && !quoted) {
            if (started) {
                tokens.push(current);
                current = '';
                started = false;
            }
        } else {
            current += character;
            started = true;
        }
    }
    if (started) {
        tokens.push(current);
    }
    return tokens;
}

/** Namespaces a profile file imports with `@namespace`, which every script using it inherits. */
export function headerNamespaces(text: string): string[] {
    return [...text.matchAll(/^[ \t]*(?:\/\/[ \t]*)?@namespace[ \t]+(\S+)[ \t]*$/gim)].map(match => match[1]);
}

/**
 * The code below a profile file's directives, which runs before every script that uses the profile.
 * Undefined when the file holds only directives and comments.
 */
export function profileSetup(body: string): string | undefined {
    const hasCode = body.split(/\r?\n/).some(line => {
        const text = line.trim();
        return text.length > 0 && !text.startsWith('//') && !/^@(?:namespace|kind|query)\s/i.test(text);
    });
    return hasCode ? body.trimEnd() : undefined;
}

/**
 * Finds the profile file `.linqrunner/<name>.linq` in `startDir` or a folder above it. Returns the
 * file and the folder its relative paths resolve against (the one that holds `.linqrunner`).
 */
export function findProfileFile(
    name: string,
    startDir: string,
    exists: (file: string) => boolean = fs.existsSync,
): { file: string; baseDir: string } | undefined {
    for (let directory = path.resolve(startDir); ; directory = path.dirname(directory)) {
        const file = path.join(directory, '.linqrunner', `${name}.linq`);
        if (exists(file)) {
            return { file, baseDir: directory };
        }
        if (path.dirname(directory) === directory) {
            return undefined;
        }
    }
}

/**
 * Layers a script's inline profile over a base profile. Lists are appended and single values
 * replace the base's. Without a base the script's directives are the whole profile. Relative
 * paths resolve against <paramref name="baseDir"/> (the script's folder), so a script and the
 * build output it points at can move together.
 */
export function applyInlineProfile(
    base: ResolvedProfile | undefined,
    inline: InlineProfile,
    baseDir: string | undefined,
    exists: (file: string) => boolean = fs.existsSync,
): ResolvedProfile {
    const absolute = (file: string) => path.isAbsolute(file) ? file : path.resolve(baseDir ?? '.', file);
    const assemblies = [...(base?.assemblies ?? [])];
    const missing = [...(base?.missing ?? [])];
    for (const assembly of inline.assemblies.map(absolute)) {
        (exists(assembly) ? assemblies : missing).push(assembly);
    }

    // A script that names its own context or factory replaces the base's way of creating one.
    const ownsContext = Boolean(inline.context || inline.contextFactoryType);
    return {
        name: base?.name ?? INLINE_PROFILE_NAME,
        targetFramework: inline.targetFramework ?? base?.targetFramework,
        efCoreVersion: inline.efCoreVersion ?? base?.efCoreVersion,
        assemblies: unique(assemblies),
        imports: base?.imports ?? [],
        packages: unique([...(base?.packages ?? []), ...inline.packages]),
        prelude: base?.prelude,
        missing,
        context: inline.context ?? (ownsContext ? undefined : base?.context),
        provider: inline.provider ?? base?.provider,
        connectionString: inline.connectionString ?? base?.connectionString,
        contextFactoryType: inline.contextFactoryType ?? (ownsContext ? undefined : base?.contextFactoryType),
        contextFactoryMethod: inline.contextFactoryMethod ?? (ownsContext ? undefined : base?.contextFactoryMethod),
        bypassQueryFilters: base?.bypassQueryFilters,
        appSettings: unique([...(base?.appSettings ?? []), ...inline.appSettings.map(absolute)]),
        services: unique([...(base?.services ?? []), ...inline.services]),
        projects: [
            ...(base?.projects ?? []),
            ...(inline.projects ?? []).map(project => ({ path: absolute(project.path), args: project.args })),
        ],
        host: Boolean(base?.host || inline.host),
        environment: inline.environment ?? base?.environment,
        contentRoot: base?.contentRoot,
    };
}

function unique(values: string[]): string[] {
    return [...new Set(values)];
}
