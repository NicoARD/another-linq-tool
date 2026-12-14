namespace LinqRunner.Scripting;

/// <summary>A <c>@project</c> directive: a project file or folder, and the <c>dotnet build</c> arguments after it.</summary>
public sealed record ProjectReference(string Path, IReadOnlyList<string> Arguments)
{
    /// <summary>Parses <c>path [build arguments]</c>; a path with spaces is written in double quotes.</summary>
    public static ProjectReference Parse(string value, string baseDirectory)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var started = false;
        foreach (var character in value)
        {
            if (character == '"')
            {
                quoted = !quoted;
                started = true;
            }
            else if (char.IsWhiteSpace(character) && !quoted)
            {
                if (started)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    started = false;
                }
            }
            else
            {
                current.Append(character);
                started = true;
            }
        }

        if (started)
        {
            tokens.Add(current.ToString());
        }

        if (tokens.Count == 0 || tokens[0].Length == 0)
        {
            throw new FormatException("@project needs a project file or folder.");
        }

        return new ProjectReference(System.IO.Path.GetFullPath(tokens[0], baseDirectory), tokens.Skip(1).ToArray());
    }
}

/// <summary>
/// The profile a script declares for itself with header directives (<c>@assembly</c>, <c>@service</c>, ...).
/// The VS Code extension reads these before it starts a runner; this is the same grammar for the
/// command-line tool (<c>cli/</c>), so a script runs standalone with no options. Keep it in step with
/// <c>extension/src/inlineProfile.ts</c>.
/// </summary>
public sealed class ScriptDirectives
{
    private static readonly HashSet<string> RunnerDirectives = new(StringComparer.OrdinalIgnoreCase) { "kind", "query", "namespace" };

    public List<string> Assemblies { get; } = [];
    /// <summary>Projects to build and reference. The caller builds them; the engine only loads assemblies.</summary>
    public List<ProjectReference> Projects { get; } = [];
    public List<string> Packages { get; } = [];
    public List<string> AppSettings { get; } = [];
    public List<string> Services { get; } = [];
    public string? Context { get; private set; }
    public string? Provider { get; private set; }
    public string? ConnectionString { get; private set; }
    public string? FactoryType { get; private set; }
    public string? FactoryMethod { get; private set; }
    public string? EfCoreVersion { get; private set; }
    public string? Framework { get; private set; }
    public string? ProfileName { get; private set; }

    /// <summary>Take the services from the application's own startup.</summary>
    public bool Host { get; private set; }
    public string? Environment { get; private set; }

    /// <summary>Namespaces taken over from a profile file by <see cref="Inherit"/>.</summary>
    public List<string> InheritedNamespaces { get; } = [];

    /// <summary>The code below a profile file's directives, which runs before every script that uses
    /// the profile (signing in as a test user, say). Null when the profile holds only directives.</summary>
    public string? InheritedSetup { get; private set; }

    /// <summary>
    /// Puts a profile file's directives underneath this script's own: the profile's lists come first
    /// and the script adds to them; a single value from the script replaces the profile's.
    /// </summary>
    public void Inherit(ScriptDirectives profile)
    {
        Projects.InsertRange(0, profile.Projects);
        Assemblies.InsertRange(0, profile.Assemblies);
        Packages.InsertRange(0, profile.Packages);
        AppSettings.InsertRange(0, profile.AppSettings);
        Services.InsertRange(0, profile.Services);
        var document = ScriptDocument.Parse(profile.Source);
        InheritedNamespaces.AddRange(document.Namespaces);
        var hasCode = document.Source.Split('\n').Any(line => line.Trim() is { Length: > 0 } text && !text.StartsWith("//", StringComparison.Ordinal));
        InheritedSetup = hasCode ? document.Source.TrimEnd() + "\n" : null;

        // A script that names its own context or factory replaces the profile's way of creating one.
        var ownsContext = Context is not null || FactoryType is not null;
        Context ??= ownsContext ? null : profile.Context;
        if (!ownsContext)
        {
            FactoryType = profile.FactoryType;
            FactoryMethod = profile.FactoryMethod;
        }

        Provider ??= profile.Provider;
        ConnectionString ??= profile.ConnectionString;
        EfCoreVersion ??= profile.EfCoreVersion;
        Framework ??= profile.Framework;
        Environment ??= profile.Environment;
        Host |= profile.Host;
    }

    /// <summary>The script with these directives blanked, so line numbers and offsets are unchanged.</summary>
    public string Source { get; private set; } = string.Empty;

    /// <summary>
    /// Reads the directive block at the top of <paramref name="source"/>. Parsing stops at the first line
    /// that is not blank, a comment, a LINQPad <c>&lt;Query&gt;</c> header, or a known directive.
    /// Relative paths resolve against <paramref name="baseDirectory"/> (the script's folder).
    /// </summary>
    public static ScriptDirectives Parse(string source, string baseDirectory)
    {
        var result = new ScriptDirectives();
        var masked = source.ToCharArray();
        var inQueryHeader = false;
        var offset = 0;

        while (offset < source.Length)
        {
            var end = source.IndexOf('\n', offset);
            var next = end < 0 ? source.Length : end + 1;
            var line = source[offset..(end < 0 ? source.Length : end)].TrimEnd('\r');
            var trimmed = line.Trim().TrimStart('﻿');

            if (inQueryHeader)
            {
                inQueryHeader = !trimmed.Contains("</Query", StringComparison.OrdinalIgnoreCase);
            }
            else if (trimmed.StartsWith("<Query", StringComparison.OrdinalIgnoreCase))
            {
                inQueryHeader = !trimmed.Contains("</Query", StringComparison.OrdinalIgnoreCase);
            }
            else if (trimmed.Length > 0)
            {
                var isComment = trimmed.StartsWith("//", StringComparison.Ordinal);
                var text = isComment ? trimmed[2..].TrimStart() : trimmed;
                var separator = text.IndexOfAny([' ', '\t']);
                var name = text.StartsWith('@') && separator > 1 ? text[1..separator]
                    : text.Equals("@host", StringComparison.OrdinalIgnoreCase) ? "host" : null;
                var value = name is null || separator < 0 ? string.Empty : text[separator..].Trim();
                var flag = name is not null && name.Equals("host", StringComparison.OrdinalIgnoreCase);

                if (name is null || (value.Length == 0 && !flag) || !name.All(char.IsAsciiLetter)
                    || !(RunnerDirectives.Contains(name) || result.Apply(name, value, baseDirectory)))
                {
                    if (!isComment)
                    {
                        break;
                    }
                }
                else if (!RunnerDirectives.Contains(name))
                {
                    for (var i = offset; i < offset + line.Length; i++)
                    {
                        masked[i] = ' ';
                    }
                }
            }

            offset = next;
        }

        result.Source = new string(masked);
        return result;
    }

    // Returns false for a name that is not a profile directive.
    private bool Apply(string name, string value, string baseDirectory)
    {
        switch (name.ToLowerInvariant())
        {
            case "assembly": Assemblies.Add(Path.GetFullPath(value, baseDirectory)); break;
            case "project": Projects.Add(ProjectReference.Parse(value, baseDirectory)); break;
            case "appsettings": AppSettings.Add(Path.GetFullPath(value, baseDirectory)); break;
            case "package": Packages.Add(value); break;
            case "service": Services.Add(value); break;
            case "context": Context = value; break;
            case "provider": Provider = value.ToLowerInvariant(); break;
            case "connection" or "connectionstring": ConnectionString = value; break;
            case "efcore": EfCoreVersion = value; break;
            case "framework": Framework = value.ToLowerInvariant(); break;
            case "profile": ProfileName ??= value; break;
            case "host": Host = true; break;
            case "environment": Environment = value; break;
            case "factory": (FactoryType, FactoryMethod) = SplitMethod(value, "@factory"); break;
            default: return false;
        }

        return true;
    }

    /// <summary>Splits <c>Namespace.Type.Method</c> into its type and method.</summary>
    public static (string Type, string Method) SplitMethod(string value, string source)
    {
        var separator = value.LastIndexOf('.');
        if (separator <= 0 || separator == value.Length - 1)
        {
            throw new FormatException($"{source} '{value}' must be 'Namespace.Type.Method'.");
        }

        return (value[..separator], value[(separator + 1)..]);
    }
}
