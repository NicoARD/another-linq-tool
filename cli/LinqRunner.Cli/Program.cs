using System.Reflection;
using System.Text;
using LinqRunner.Cli;
using LinqRunner.Data;
using LinqRunner.Results;
using LinqRunner.Scripting;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

// linqrunner: runs one C# query script with the same engine the VS Code extension uses.
// Exit codes: 0 success, 1 the script failed, 2 bad usage or setup, 130 cancelled.
const int ExitSuccess = 0, ExitScriptFailed = 1, ExitUsage = 2, ExitCancelled = 130;

Console.OutputEncoding = Encoding.UTF8;

// The background processes that keep applications loaded between runs (see Warm).
if (args is ["server", var verb, ..])
{
    switch (verb)
    {
        case "status" when args.Length == 2:
            return await Warm.StatusAsync();
        case "stop" when args.Length == 2:
            return await Warm.StopAsync();
        case "run" when args.Length == 3:
            return await Warm.ServeAsync(args[2]);
        default:
            return Fail("Usage: linqrunner server status | linqrunner server stop");
    }
}

CommandLine command;
try
{
    command = CommandLine.Parse(args);
}
catch (UsageException ex)
{
    return Fail(ex.Message);
}

if (command.Has("help") || args.Length == 0)
{
    Console.WriteLine(CommandLine.Help());
    return ExitSuccess;
}

if (command.Has("version"))
{
    var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    // The build's commit follows the version, so two installs of one version can be told apart.
    var parts = version?.Split('+') ?? [];
    var commit = parts.Length > 1 && parts[1].Length >= 7 ? $"{parts[1][..7]}, " : string.Empty;
    Console.WriteLine($"linqrunner {parts.FirstOrDefault()} ({commit}.NET {Environment.Version})");
    return ExitSuccess;
}

var formatName = (command.Has("json") ? "json" : command.Single("format") ?? Environment.GetEnvironmentVariable("LINQRUNNER_FORMAT") ?? "text").ToLowerInvariant();
if (formatName == "md")
{
    formatName = "markdown";
}

if (formatName is not ("text" or "markdown" or "csv" or "json"))
{
    return Fail($"Unknown format '{formatName}'. Use text, markdown, csv, or json.");
}

var describing = command.Has("describe") || command.Has("describe-type");
if (command.Script is null && !describing)
{
    return Fail("No script given.");
}

var rowLimit = 1000;
if (command.Single("limit") is { } limit && (!int.TryParse(limit, out rowLimit) || rowLimit < 1))
{
    return Fail($"--limit must be a positive number, not '{limit}'.");
}

string source, scriptName, baseDirectory;
if (command.Script is null)
{
    // --describe with settings given as options only.
    source = string.Empty;
    scriptName = "<describe>";
    baseDirectory = Environment.CurrentDirectory;
}
else if (command.Script == "-")
{
    source = await Console.In.ReadToEndAsync();
    scriptName = "<stdin>";
    baseDirectory = Environment.CurrentDirectory;
}
else if (File.Exists(command.Script))
{
    var path = Path.GetFullPath(command.Script);
    source = await File.ReadAllTextAsync(path);
    scriptName = command.Script;
    baseDirectory = Path.GetDirectoryName(path)!;
}
else
{
    return Fail($"Script file not found: {command.Script}", usageHint: false);
}

// The script's own profile directives supply whatever the command line does not.
ScriptDirectives directives;
string? factoryType = null, factoryMethod = null;
List<ProjectReference> projects;
try
{
    directives = ScriptDirectives.Parse(source, baseDirectory);

    // A profile file holds the settings shared by a project's scripts: `.linqrunner/<name>.linq` in the
    // script's folder or one above it. `default` applies on its own; @profile or --profile names another.
    var profileName = command.Single("profile") ?? directives.ProfileName;
    if (!command.Has("no-profile") && FindProfile(profileName ?? "default", baseDirectory) is { } profileFile)
    {
        // Paths in a profile are relative to the folder that holds `.linqrunner`, usually the repository root.
        var profileFolder = Path.GetDirectoryName(profileFile)!;
        var profileBase = Path.GetFileName(profileFolder) == ".linqrunner" ? Path.GetDirectoryName(profileFolder)! : profileFolder;
        directives.Inherit(ScriptDirectives.Parse(File.ReadAllText(profileFile), profileBase));
        if (command.Has("verbose"))
        {
            Console.Error.WriteLine($"profile {profileFile}");
        }
    }
    else if (command.Single("profile") is { } requested)
    {
        return Fail($"Profile '{requested}' not found: no .linqrunner/{requested}.linq in {baseDirectory} or a folder above it.", usageHint: false);
    }
    else
    {
        if (directives.ProfileName is not null && !command.Has("no-profile") && !command.Has("quiet"))
        {
            Console.Error.WriteLine(
                $"warning: @profile '{directives.ProfileName}' ignored: no .linqrunner/{directives.ProfileName}.linq was found. " +
                "Profiles saved in the VS Code extension are not available here.");
        }

        if (command.Has("verbose"))
        {
            Console.Error.WriteLine("profile none");
        }
    }

    projects = [.. directives.Projects, .. command.All("project").Select(value => ProjectReference.Parse(value, Environment.CurrentDirectory))];
    if (command.Single("factory") is { } factory)
    {
        (factoryType, factoryMethod) = ScriptDirectives.SplitMethod(factory, "--factory");
    }
}
catch (FormatException ex)
{
    return Fail(ex.Message, usageHint: false);
}

if (directives.Framework is not null && directives.Framework != $"net{Environment.Version.Major}.0" && !command.Has("quiet"))
{
    Console.Error.WriteLine(
        $"warning: @framework {directives.Framework} ignored. Running on .NET {Environment.Version.Major}; " +
        "set DOTNET_ROLL_FORWARD or install the runtime you want.");
}

var dbRequest = new DbContextRequest
{
    Context = command.Single("context") ?? directives.Context,
    Provider = command.Single("provider")?.ToLowerInvariant() ?? directives.Provider,
    ConnectionString = command.Single("connection") ?? directives.ConnectionString,
    FactoryType = factoryType ?? directives.FactoryType,
    FactoryMethod = factoryType is null ? directives.FactoryMethod : factoryMethod,
    EfCoreVersion = command.Single("ef-version") ?? directives.EfCoreVersion,
    BypassQueryFilters = command.Has("bypass-query-filters"),
    Rollback = command.Has("rollback") && !describing,
};

// With --host the application reads its settings from its content root: the project's folder when a
// project is named (as with `dotnet run`), otherwise the folder of the first assembly.
var firstAssembly = directives.Assemblies.Concat(command.All("assembly").Select(Path.GetFullPath)).FirstOrDefault();
var contentRoot = projects.Count > 0
    ? (Directory.Exists(projects[0].Path) ? projects[0].Path : Path.GetDirectoryName(projects[0].Path))
    : firstAssembly is null ? null : Path.GetDirectoryName(firstAssembly);

var servicesRequest = new ServicesRequest
{
    ContentRoot = contentRoot,
    KeepLogging = command.Has("logs"),
    AppSettings = [.. directives.AppSettings, .. command.All("appsettings").Select(Path.GetFullPath)],
    Configurators = [.. directives.Services, .. command.All("service")],
    Host = directives.Host || command.Has("host"),
    Environment = command.Single("environment") ?? directives.Environment,
};

// The engine skips files that do not exist, which suits a saved profile in the editor but hides a
// mistyped path here: the script would then fail later with an unrelated "type not found" error.
List<string> projectAssemblies = [];
try
{
    foreach (var project in projects)
    {
        projectAssemblies.Add(ProjectResolver.Resolve(project, build: !command.Has("no-build"), command.Has("verbose"), command.Has("quiet"), Console.Error));
    }
}
catch (ProjectException ex)
{
    return Fail(ex.Message, usageHint: false);
}

string[] assemblyPaths = [.. projectAssemblies, .. directives.Assemblies, .. command.All("assembly").Select(Path.GetFullPath)];
foreach (var (kind, path) in assemblyPaths.Select(path => ("Assembly", path))
    .Concat(servicesRequest.AppSettings.Select(path => ("Settings file", path))))
{
    if (!File.Exists(path))
    {
        return Fail($"{kind} not found: {path}", usageHint: false);
    }
}

// First Ctrl+C asks the script to stop; a script stuck in synchronous code cannot observe that,
// so the process ends shortly after. A second Ctrl+C ends it immediately.
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cancellation.IsCancellationRequested)
    {
        return;
    }

    e.Cancel = true;
    cancellation.Cancel();
    _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => Environment.Exit(ExitCancelled));
};

// --describe runs a script of its own in place of the user's, so it reports exactly what a script
// with these settings can see. The user's script supplies only its directives.
var scriptSource = directives.Source;

// A profile file's code runs ahead of the script. Compile errors are reported by the script's own
// line numbers, so the lines the setup takes are counted and taken off again below.
var setupLines = 0;
if (directives.InheritedSetup is { } setup && !describing)
{
    scriptSource = setup + scriptSource;
    setupLines = setup.Count(character => character == '\n');
}

if (describing)
{
    static string Literal(string value) => "@\"" + value.Replace("\"", "\"\"") + "\"";
    IEnumerable<string?> subjects = [.. command.Has("describe") ? new string?[] { null } : [], .. command.All("describe-type")];
    scriptSource = string.Join("\nSystem.Console.WriteLine();\n", subjects.Select(name =>
        "System.Console.WriteLine(LinqRunner.Introspection.Describer.Describe(" +
        $"new string[] {{ {string.Join(", ", assemblyPaths.Select(Literal))} }}, " +
        $"{(name is null ? "null" : Literal(name))}, " +
        $"{(dbRequest.IsConfigured ? "Db" : "null")}, {(servicesRequest.IsConfigured ? "Services" : "null")}));"));
}

var request = new RunRequest
{
    Source = scriptSource,
    RowLimit = rowLimit,
    Assemblies = assemblyPaths,
    Imports = [.. directives.InheritedNamespaces, .. command.All("import")],
    Packages = [.. directives.Packages, .. command.All("package")],
    Db = dbRequest,
    Services = servicesRequest,
    CompileOnly = command.Has("check") && !describing,

    // Under --host the application runs from its content root, as it does with `dotnet run`, so relative
    // paths in its settings (a SQLite file, a log folder) mean what they mean when the application runs.
    // Every path given to this tool has been made absolute by now.
    WorkingDirectory = servicesRequest.Host && contentRoot is not null && Directory.Exists(contentRoot)
        ? contentRoot
        : Environment.CurrentDirectory,
};

// A background process that already has everything loaded runs the script when it can. The
// application's own log lines go to this process's standard error, which only a foreground run has.
ExecuteResult? result = null;
if (!command.Has("no-server") && !Warm.Disabled && !servicesRequest.KeepLogging)
{
    var warm = await Warm.TryRunAsync(request, cancellation.Token);
    result = warm.Result;
    Console.Error.Write(warm.ErrorOutput);
    if (command.Has("verbose"))
    {
        Console.Error.WriteLine($"background process {warm.Note}{(result is null ? "; running here" : string.Empty)}");
    }
}

result ??= await request.RunAsync(cancellation.Token);

foreach (var diagnostic in setupLines > 0 ? result.Diagnostics ?? [] : [])
{
    if (diagnostic.Line >= setupLines)
    {
        diagnostic.Line -= setupLines;
    }
    else
    {
        diagnostic.Message = $"(in the profile's setup code, line {diagnostic.Line + 1}) {diagnostic.Message}";
        diagnostic.Line = 0;
        diagnostic.Character = 0;
    }
}

if (command.Has("check") && !describing && result.Status == "success" && formatName != "json")
{
    Console.WriteLine("ok: the settings load and the script compiles. It was not run.");
}

if (formatName == "json")
{
    Console.WriteLine(JsonConvert.SerializeObject(result, new JsonSerializerSettings
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore,
        Formatting = Formatting.Indented,
    }));
}
else
{
    // --describe prints prose of its own, so it is not reformatted.
    var outputFormat = describing ? OutputFormat.Text : Enum.Parse<OutputFormat>(formatName, ignoreCase: true);
    ResultRenderer.Render(result, scriptName, command.Has("sql"), command.Has("verbose"), Console.Out, Console.Error, outputFormat);
}

if (dbRequest.Rollback && !command.Has("check") && !command.Has("quiet") && result.Status is "success" or "runtimeError")
{
    Console.Error.WriteLine("rolled back: changes made through Db were not kept.");
}

return result.Status switch
{
    "success" => ExitSuccess,
    "cancelled" => ExitCancelled,
    "infrastructureError" => ExitUsage,
    _ => ExitScriptFailed,
};

static string? FindProfile(string name, string startDirectory)
{
    if (name.EndsWith(".linq", StringComparison.OrdinalIgnoreCase) && File.Exists(name))
    {
        return Path.GetFullPath(name);
    }

    for (var directory = new DirectoryInfo(startDirectory); directory is not null; directory = directory.Parent)
    {
        var candidate = Path.Combine(directory.FullName, ".linqrunner", name + ".linq");
        if (File.Exists(candidate))
        {
            return candidate;
        }
    }

    return null;
}

static int Fail(string message, bool usageHint = true)
{
    Console.Error.WriteLine($"error: {message}");
    if (usageHint)
    {
        Console.Error.WriteLine("Run 'linqrunner --help' for usage.");
    }

    return 2;
}
