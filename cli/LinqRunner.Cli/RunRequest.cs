using LinqRunner.Data;
using LinqRunner.Results;
using LinqRunner.Scripting;

namespace LinqRunner.Cli;

/// <summary>
/// One script execution with every setting already resolved: what the command line, the script's
/// directives and the profile file add up to. It is run either in this process or by a background
/// process that already has the engine and the application's assemblies loaded.
/// </summary>
internal sealed class RunRequest
{
    public string Source { get; set; } = string.Empty;

    public int RowLimit { get; set; } = 1000;

    public string[] Assemblies { get; set; } = [];

    public string[] Imports { get; set; } = [];

    public string[] Packages { get; set; } = [];

    public DbContextRequest Db { get; set; } = new();

    public ServicesRequest Services { get; set; } = new();

    public bool CompileOnly { get; set; }

    /// <summary>The folder the script runs in: the caller's, or the application's content root under --host.</summary>
    public string? WorkingDirectory { get; set; }

    public Task<ExecuteResult> RunAsync(CancellationToken cancellationToken)
    {
        if (WorkingDirectory is not null && Directory.Exists(WorkingDirectory))
        {
            Environment.CurrentDirectory = WorkingDirectory;
        }

        return ScriptExecutor.ExecuteAsync(
            Source,
            RowLimit,
            Assemblies,
            Imports,
            Packages,
            Db,
            cancellationToken,
            servicesRequest: Services,
            compileOnly: CompileOnly);
    }
}
