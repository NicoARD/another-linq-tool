using System.Diagnostics;
using System.Text.Json;
using LinqRunner.Scripting;

namespace LinqRunner.Cli;

/// <summary>A project could not be built or located: reported as a setup failure (exit code 2).</summary>
internal sealed class ProjectException(string message) : Exception(message);

/// <summary>
/// Turns a <c>@project</c> reference into the assembly it produces: asks MSBuild where the output goes,
/// builds the project (unless told not to), and returns the DLL. This keeps a script from running
/// against a stale build or a guessed <c>bin/Debug/...</c> path.
/// </summary>
internal static class ProjectResolver
{
    public static string Resolve(ProjectReference project, bool build, bool verbose, TextWriter log)
    {
        var path = FindProjectFile(project.Path);
        var properties = MSBuildProperties(project.Arguments);
        var buildArguments = project.Arguments.ToList();

        var (targetPath, frameworks) = Evaluate(path, properties);
        if (targetPath.Length == 0 && frameworks.Length > 0)
        {
            // A multi-targeted project has one output per framework. Use the newest this runtime can load.
            var framework = PickFramework(frameworks)
                ?? throw new ProjectException(
                    $"{Path.GetFileName(path)} targets {string.Join(", ", frameworks)}, none of which runs on .NET {Environment.Version.Major}. " +
                    "Choose one with '-f <framework>'.");
            properties = [.. properties, $"-p:TargetFramework={framework}"];
            buildArguments.AddRange(["-f", framework]);
            (targetPath, _) = Evaluate(path, properties);
        }

        if (targetPath.Length == 0)
        {
            throw new ProjectException($"Could not determine the output assembly of {path}.");
        }

        if (!targetPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProjectException($"{Path.GetFileName(path)} produces '{Path.GetFileName(targetPath)}', which is not a .NET assembly a script can load.");
        }

        if (build && IsLocked(targetPath))
        {
            // The application is running from its build output, so a normal build could not replace
            // those files. Build to a folder of this tool's own instead: the script still sees the
            // current code, and the running application is left alone.
            var privateOutput = Path.Combine(Path.GetDirectoryName(path)!, "obj", "linqrunner").Replace('\\', '/') + "/";
            properties = [.. properties, $"-p:OutDir={privateOutput}"];
            buildArguments.Add($"-p:OutDir={privateOutput}");
            (targetPath, _) = Evaluate(path, properties);
            log.WriteLine(
                $"note: {Path.GetFileNameWithoutExtension(path)} is running and holds its build output, so it was built to {privateOutput} instead. " +
                "The script uses the current code; the running application does not.");
        }

        if (build)
        {
            if (verbose)
            {
                log.WriteLine($"building {path} {string.Join(' ', buildArguments)}".TrimEnd());
            }

            var (exitCode, output) = Run(["build", path, "-nologo", "-v:q", "-clp:NoSummary", .. buildArguments]);
            if (exitCode != 0)
            {
                throw new ProjectException($"Build failed: {path}{Environment.NewLine}{output.Trim()}");
            }
        }

        if (!File.Exists(targetPath))
        {
            throw new ProjectException(
                $"{Path.GetFileName(path)} has not been built: {targetPath} does not exist." +
                (build ? string.Empty : " Run without --no-build."));
        }

        return targetPath;
    }

    // A loaded assembly cannot be opened for writing on Windows. Elsewhere a running application does
    // not hold its files, and this is always false.
    private static bool IsLocked(string file)
    {
        if (!File.Exists(file))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string FindProjectFile(string path)
    {
        if (File.Exists(path))
        {
            return path;
        }

        if (Directory.Exists(path))
        {
            var candidates = Directory.EnumerateFiles(path, "*.*proj").Where(file => !file.EndsWith(".user", StringComparison.OrdinalIgnoreCase)).ToList();
            return candidates.Count switch
            {
                1 => candidates[0],
                0 => throw new ProjectException($"No project file in {path}."),
                _ => throw new ProjectException($"Several project files in {path}; name one: {string.Join(", ", candidates.Select(Path.GetFileName))}."),
            };
        }

        throw new ProjectException($"Project not found: {path}");
    }

    /// <summary>The <c>dotnet build</c> arguments that change where the output goes, as MSBuild properties.</summary>
    private static List<string> MSBuildProperties(IReadOnlyList<string> arguments)
    {
        var properties = new List<string>();
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            string? Value(string shortName, string longName)
            {
                if (argument == shortName || argument == longName)
                {
                    return i + 1 < arguments.Count ? arguments[++i] : throw new ProjectException($"@project: '{argument}' needs a value.");
                }

                return argument.StartsWith(longName + "=", StringComparison.Ordinal) ? argument[(longName.Length + 1)..] : null;
            }

            if (Value("-c", "--configuration") is { } configuration)
            {
                properties.Add($"-p:Configuration={configuration}");
            }
            else if (Value("-f", "--framework") is { } framework)
            {
                properties.Add($"-p:TargetFramework={framework}");
            }
            else if (Value("-r", "--runtime") is { } runtime)
            {
                properties.Add($"-p:RuntimeIdentifier={runtime}");
            }
            else if (Value("-a", "--arch") is { } architecture)
            {
                properties.Add($"-p:Platform={architecture}");
            }
            else if (argument.StartsWith("-p:", StringComparison.OrdinalIgnoreCase)
                || argument.StartsWith("/p:", StringComparison.OrdinalIgnoreCase)
                || argument.StartsWith("--property:", StringComparison.OrdinalIgnoreCase))
            {
                properties.Add(argument);
            }
        }

        return properties;
    }

    private static (string TargetPath, string[] Frameworks) Evaluate(string path, IReadOnlyList<string> properties)
    {
        var (exitCode, output) = Run(["msbuild", path, "-nologo", "-getProperty:TargetPath", "-getProperty:TargetFrameworks", .. properties]);
        if (exitCode != 0)
        {
            throw new ProjectException($"Could not read {path}:{Environment.NewLine}{output.Trim()}");
        }

        try
        {
            using var document = JsonDocument.Parse(output);
            var values = document.RootElement.GetProperty("Properties");
            return (
                values.GetProperty("TargetPath").GetString() ?? string.Empty,
                (values.GetProperty("TargetFrameworks").GetString() ?? string.Empty)
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ProjectException($"Could not read the output path of {path}. The .NET SDK 8 or newer is required.{Environment.NewLine}{output.Trim()}");
        }
    }

    private static string? PickFramework(string[] frameworks) => frameworks
        .Select(framework => (Name: framework, Version: Version.TryParse(framework.StartsWith("net", StringComparison.OrdinalIgnoreCase) ? framework[3..].Split('-')[0] : string.Empty, out var version) ? version : null))
        .Where(item => item.Version is not null && item.Version.Major >= 5 && item.Version.Major <= Environment.Version.Major)
        .OrderByDescending(item => item.Version)
        .Select(item => item.Name)
        .FirstOrDefault();

    private static (int ExitCode, string Output) Run(IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // Keep the build's messages in one language and out of the terminal's colour handling.
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        start.Environment["DOTNET_NOLOGO"] = "1";

        try
        {
            using var process = Process.Start(start) ?? throw new ProjectException("Could not start 'dotnet'.");
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output.Length > 0 ? output : error.Result);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ProjectException("'dotnet' was not found on PATH. @project needs the .NET SDK.");
        }
    }
}
