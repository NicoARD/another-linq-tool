namespace LinqRunner.Cli;

/// <summary>A command-line mistake: reported with a usage hint and exit code 2.</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>The parsed command line.</summary>
internal sealed class CommandLine
{
    private sealed record Option(string Name, string? Alias, string? ValueName, bool Repeatable, string Help);

    private static readonly Option[] Options =
    [
        new("profile", null, "name", false, "Use the settings in .linqrunner/<name>.linq (default: default, when that file exists)."),
        new("no-profile", null, null, false, "Ignore profile files."),
        new("project", null, "path", true, "Build a project and reference its output. Build arguments may follow the path in the same value."),
        new("no-build", null, null, false, "Do not build projects; use their existing output."),
        new("assembly", "a", "path", true, "Reference a DLL."),
        new("import", "i", "namespace", true, "Import a namespace."),
        new("package", "p", "id[@version]", true, "Restore and reference a NuGet package."),
        new("host", null, null, false, "Use the services of the application's own startup (its Program.cs), without starting it."),
        new("environment", null, "name", false, "Hosting environment for --host (default Development)."),
        new("logs", null, null, false, "With --host, keep the application's own logging, so its log lines are printed."),
        new("appsettings", null, "path", true, "Load a configuration JSON file; later files override earlier ones."),
        new("service", null, "Type.Method", true, "Run a service registration method (Namespace.Type.Method)."),
        new("context", null, "type", false, "DbContext type exposed to the script as Db."),
        new("provider", null, "name", false, "Database provider: sqlite or sqlserver."),
        new("connection", null, "string", false, "Connection string for the provider."),
        new("factory", null, "Type.Method", false, "Custom DbContext factory method (Namespace.Type.Method)."),
        new("ef-version", null, "version", false, "EF Core version, when the provider must be restored."),
        new("bypass-query-filters", null, null, false, "Ignore EF Core global query filters for reads."),
        new("check", null, null, false, "Load everything and compile the script, but do not run it."),
        new("describe", null, null, false, "List what a script can use: globals, Db sets, services, and public types. Needs no script."),
        new("describe-type", null, "name", true, "Show the public members of the types matching a name, or the types in a namespace. Needs no script."),
        new("rollback", null, null, false, "Run inside a transaction on Db and roll it back at the end, so database changes are not kept."),
        new("limit", null, "rows", false, "Maximum rows shown for a sequence (default 1000)."),
        new("sql", null, null, false, "Also print the SQL that EF Core ran."),
        new("format", null, "name", false, "Output format: text (default), markdown, csv, or json. The LINQRUNNER_FORMAT variable sets the default."),
        new("json", null, null, false, "Same as --format json: the full result object."),
        new("no-server", null, null, false, "Run in this process instead of the background process that keeps things loaded between runs."),
        new("quiet", "q", null, false, "Do not print notes and warnings, only results and errors."),
        new("verbose", "v", null, false, "Print stack traces and timing."),
        new("help", "h", null, false, "Show this help."),
        new("version", null, null, false, "Show the version."),
    ];

    private readonly Dictionary<string, List<string>> values = new(StringComparer.Ordinal);

    public string? Script { get; private set; }

    public bool Has(string name) => values.ContainsKey(name);

    public string? Single(string name) => values.TryGetValue(name, out var list) ? list[^1] : null;

    public IReadOnlyList<string> All(string name) => values.TryGetValue(name, out var list) ? list : [];

    public static CommandLine Parse(string[] args)
    {
        var result = new CommandLine();
        var optionsEnded = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (optionsEnded || arg == "-" || !arg.StartsWith('-'))
            {
                if (result.Script is not null)
                {
                    throw new UsageException($"Unexpected argument '{arg}'. Only one script can be run at a time.");
                }

                result.Script = arg;
                continue;
            }

            if (arg == "--")
            {
                optionsEnded = true;
                continue;
            }

            // --name value, --name=value, -a value
            string key = arg, inlineValue = string.Empty;
            var hasInlineValue = false;
            var equals = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && equals > 0)
            {
                key = arg[..equals];
                inlineValue = arg[(equals + 1)..];
                hasInlineValue = true;
            }

            var option = Options.FirstOrDefault(o => key == "--" + o.Name || (o.Alias is not null && key == "-" + o.Alias))
                ?? throw new UsageException($"Unknown option '{key}'.");

            var list = result.values.TryGetValue(option.Name, out var existing) ? existing : result.values[option.Name] = [];
            if (option.ValueName is null)
            {
                if (hasInlineValue)
                {
                    throw new UsageException($"Option '--{option.Name}' does not take a value.");
                }

                list.Add("true");
                continue;
            }

            if (list.Count > 0 && !option.Repeatable)
            {
                throw new UsageException($"Option '--{option.Name}' was given more than once.");
            }

            if (!hasInlineValue)
            {
                if (i + 1 >= args.Length)
                {
                    throw new UsageException($"Option '--{option.Name}' needs a value: --{option.Name} <{option.ValueName}>.");
                }

                inlineValue = args[++i];
            }

            list.Add(inlineValue);
        }

        return result;
    }

    public static string Help()
    {
        var rows = Options.Select(option => (
            Left: (option.Alias is null ? "    " : $"-{option.Alias}, ") + "--" + option.Name
                + (option.ValueName is null ? string.Empty : $" <{option.ValueName}>"),
            Right: option.Help + (option.Repeatable ? " Repeatable." : string.Empty))).ToList();
        var width = rows.Max(row => row.Left.Length);

        return $"""
            Run a C# query script against your own assemblies, packages, services, and EF Core models.

            Usage:
              linqrunner <script> [options]
              linqrunner - [options]            Read the script from standard input.
              linqrunner --describe [options]   List what a script can use; no script needed.
              linqrunner server status|stop     Show or end the background processes.

            Examples:
              linqrunner query.linq --format markdown
              echo "Db.Customers.Count()" | linqrunner - --project src/MyApp --host
              linqrunner --describe --project src/MyApp --host
              linqrunner fix.linq --rollback --sql

            Options:
            {string.Join(Environment.NewLine, rows.Select(row => $"  {row.Left.PadRight(width)}  {row.Right}"))}

            A script can carry its own settings as directives at the top, so it needs no options:
              @project, @host, @environment, @assembly, @package, @namespace, @appsettings, @service,
              @context, @provider, @connection, @factory, @efcore, @profile
            Options add to repeatable directives and override single-value ones.
            Relative paths in directives resolve from the script's folder.

            Settings shared by many scripts go in a profile file of directives, .linqrunner/default.linq,
            in the script's folder or one above it. Paths in it are relative to the folder holding .linqrunner.
            Code below the directives in a profile file runs before every script that uses it.

            To make repeat runs quick, a background process keeps the compiler and the referenced assemblies
            loaded. It ends by itself after 10 minutes without work or when a build changes those assemblies.
            Services are still built anew for every script; static fields keep their values between runs.
            --no-server, or LINQRUNNER_NO_SERVER=1, runs everything in the foreground.

            Exit codes: 0 success, 1 the script failed, 2 bad usage or setup, 130 cancelled.
            """;
    }
}
