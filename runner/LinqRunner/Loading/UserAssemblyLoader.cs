using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using LinqRunner.Scripting;
using Microsoft.CodeAnalysis;

namespace LinqRunner.Loading;

/// <summary>
/// Loads user-configured application DLLs so scripts can reference their types.
///
/// Design for the POC:
/// - Assemblies are read as bytes and loaded via <see cref="AssemblyLoadContext.LoadFromStream(System.IO.Stream)"/>,
///   so the original files are NOT locked and can be rebuilt while the runner is alive.
/// - Everything loads into the default context (no separate collectible context), which keeps
///   assembly identity unambiguous between the script submission and the loaded types.
/// - A single <see cref="AssemblyLoadContext.Resolving"/> hook resolves each loaded assembly's
///   dependencies by probing the directories the configured assemblies live in.
/// - Because the default context cannot be unloaded, picking up a NEW build requires restarting the
///   runner process (LINQ: Restart Runner) — matching the architecture's "process restart" reload model.
/// </summary>
public static class UserAssemblyLoader
{
    private static readonly object Gate = new();

    // simple assembly name -> file path, used by the runtime dependency-resolution hook.
    private static readonly Dictionary<string, string> ProbeRegistry = new(StringComparer.OrdinalIgnoreCase);

    // absolute path -> already-loaded assembly, so repeated executions reuse one instance.
    private static readonly Dictionary<string, Assembly> LoadedByPath = new(StringComparer.OrdinalIgnoreCase);

    // absolute path -> Roslyn reference for the current file contents. Creating a reference from an
    // image reads and retains the whole DLL, so reuse it until the file's inexpensive stamp changes.
    private static readonly Dictionary<string, MetadataCacheEntry> MetadataByPath = new(StringComparer.OrdinalIgnoreCase);

    // directories the configured assemblies live in, used to probe managed + native dependencies.
    private static readonly HashSet<string> ProbeDirectories = new(StringComparer.OrdinalIgnoreCase);

    // deps.json-driven resolvers (one per configured assembly) that pick the correct RID-specific files
    // (e.g. runtimes/win/lib/... for Microsoft.Data.SqlClient) rather than the throwing bin-root facade.
    private static readonly List<AssemblyDependencyResolver> DepsResolvers = [];
    private static readonly HashSet<string> DepsResolverPaths = new(StringComparer.OrdinalIgnoreCase);

    // simple names registered from additional shared frameworks (not the app's own output), so the
    // type search never loads the whole framework while looking for a user type.
    private static readonly HashSet<string> SharedFrameworkNames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> RegisteredFrameworkDirectories = new(StringComparer.OrdinalIgnoreCase);

    private static bool resolverInstalled;

    public sealed class Result
    {
        public List<Assembly> Assemblies { get; } = [];
        public List<MetadataReference> References { get; } = [];
    }

    public static Result Load(IReadOnlyList<string> assemblyPaths)
    {
        lock (Gate)
        {
            InstallResolver();

            var result = new Result();
            var requestedPaths = assemblyPaths
                .Select(Path.GetFullPath)
                .Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Index sibling directories so transitive dependencies can be probed at runtime.
            foreach (var directory in requestedPaths.Select(Path.GetDirectoryName).Distinct())
            {
                if (directory is null)
                {
                    continue;
                }

                ProbeDirectories.Add(directory);

                foreach (var dll in Directory.EnumerateFiles(directory, "*.dll"))
                {
                    ProbeRegistry.TryAdd(Path.GetFileNameWithoutExtension(dll), dll);
                }
            }

            // Apps on extra shared frameworks (e.g. ASP.NET Core) rely on them for assemblies such as
            // Microsoft.Extensions.Logging.Abstractions. Since the .NET 10 SDK prunes framework-provided
            // packages, those are no longer copied beside the app, but the runner only runs on
            // Microsoft.NETCore.App. Register the framework's assemblies as a fallback after the app's own.
            foreach (var directory in requestedPaths.Select(Path.GetDirectoryName).Distinct())
            {
                if (directory is not null)
                {
                    RegisterSharedFrameworks(directory);
                }
            }

            // Package build outputs can contain an unsupported facade in the root and the real
            // implementation under runtimes/<rid>/lib. Load the implementation explicitly when one
            // exists; otherwise the facade can win before AssemblyDependencyResolver is consulted.
            var fullPaths = requestedPaths
                .Select(SelectRuntimeAsset)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                // A restored provider can copy the same EF dependency already published beside the
                // application. Load one canonical file per assembly identity; a process cannot load
                // competing versions with the same simple name into its default context.
                .GroupBy(AssemblySimpleName, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            foreach (var path in requestedPaths)
            {
                if (DepsResolverPaths.Add(path))
                {
                    try
                    {
                        DepsResolvers.Add(new AssemblyDependencyResolver(path));
                    }
                    catch
                    {
                        // No deps.json beside this assembly; sibling probing still applies.
                    }
                }
            }

            foreach (var path in fullPaths)
            {
                if (!LoadedByPath.TryGetValue(path, out var assembly))
                {
                    var bytes = File.ReadAllBytes(path);
                    assembly = AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(bytes));
                    LoadedByPath[path] = assembly;
                    MetadataByPath[path] = CreateMetadataEntry(path, bytes);
                }

                result.Assemblies.Add(assembly);
                result.References.Add(GetMetadataReference(path));
            }

            // Also reference sibling DLLs that are NOT part of the shared framework (e.g. EF Core, the
            // provider, other app dependencies) so their types are usable at compile time, not just at
            // runtime. Framework assemblies are excluded to avoid duplicate references.
            var referencedPaths = new HashSet<string>(fullPaths, StringComparer.OrdinalIgnoreCase);
            var referencedNames = fullPaths
                .Select(Path.GetFileNameWithoutExtension)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, path) in ProbeRegistry)
            {
                if (FrameworkReferences.Names.Contains(name)
                    || referencedNames.Contains(name)
                    || referencedPaths.Contains(path))
                {
                    continue;
                }

                try
                {
                    result.References.Add(GetMetadataReference(path));
                    referencedPaths.Add(path);
                }
                catch
                {
                    // Skip anything that isn't a valid managed assembly.
                }
            }

            return result;
        }
    }

    /// <summary>Loads an assembly by simple name from the probed directories (used for framework/provider
    /// assemblies the DbContext builder needs via reflection). Returns null if it cannot be found.</summary>
    public static Assembly? LoadByName(string simpleName)
    {
        lock (Gate)
        {
            if (ProbeRegistry.TryGetValue(simpleName, out var path) && File.Exists(path))
            {
                path = SelectRuntimeAsset(path);
                if (LoadedByPath.TryGetValue(path, out var existing))
                {
                    return existing;
                }

                var assembly = AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
                LoadedByPath[path] = assembly;
                return assembly;
            }
        }

        return AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Finds a type by full name across the explicitly loaded assemblies, already-loaded assemblies, and
    /// finally the (lazily loaded) sibling DLLs in the probed directories. This lets a DbContext declared
    /// in a referenced-project assembly be found even when only one DLL from the folder was configured.
    /// </summary>
    public static Type? ResolveType(string fullName, IReadOnlyList<Assembly> preferred)
    {
        foreach (var assembly in preferred)
        {
            if (assembly.GetType(fullName) is { } type)
            {
                return type;
            }
        }

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetType(fullName) is { } type)
            {
                return type;
            }
        }

        List<string> siblingNames;
        lock (Gate)
        {
            siblingNames = ProbeRegistry.Keys.ToList();
        }

        foreach (var name in siblingNames)
        {
            if (FrameworkReferences.Names.Contains(name) || SharedFrameworkNames.Contains(name))
            {
                continue;
            }

            try
            {
                if (LoadByName(name)?.GetType(fullName) is { } type)
                {
                    return type;
                }
            }
            catch
            {
                // Skip anything that isn't a loadable managed assembly.
            }
        }

        return null;
    }

    private static void InstallResolver()
    {
        if (resolverInstalled)
        {
            return;
        }

        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            if (name.Name is null)
            {
                return null;
            }

            lock (Gate)
            {
                // deps.json-driven resolution first (handles RID-specific assemblies like Microsoft.Data.SqlClient).
                foreach (var resolver in DepsResolvers)
                {
                    var resolved = resolver.ResolveAssemblyToPath(name);
                    if (resolved is not null && File.Exists(resolved))
                    {
                        try
                        {
                            return context.LoadFromStream(new MemoryStream(File.ReadAllBytes(resolved)));
                        }
                        catch
                        {
                            // try the next resolver / the flat probe fallback.
                        }
                    }
                }

                if (ProbeRegistry.TryGetValue(name.Name, out var path) && File.Exists(path))
                {
                    try
                    {
                        path = SelectRuntimeAsset(path);
                        return context.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
                    }
                    catch
                    {
                        return null;
                    }
                }
            }

            return null;
        };

        // Native libraries (e.g. e_sqlite3) are resolved from the app's runtimes/<rid>/native folders,
        // which the default native search path does not cover for dynamically loaded assemblies.
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (assembly, libraryName) =>
        {
            lock (Gate)
            {
                foreach (var resolver in DepsResolvers)
                {
                    var resolved = resolver.ResolveUnmanagedDllToPath(libraryName);
                    if (resolved is not null && File.Exists(resolved) && NativeLibrary.TryLoad(resolved, out var resolvedHandle))
                    {
                        return resolvedHandle;
                    }
                }

                foreach (var directory in NativeProbeDirectories())
                {
                    foreach (var candidate in NativeFileNames(libraryName))
                    {
                        var path = Path.Combine(directory, candidate);
                        if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
                        {
                            return handle;
                        }
                    }
                }
            }

            return IntPtr.Zero;
        };

        resolverInstalled = true;
    }

    /// <summary>
    /// Reads the app's *.runtimeconfig.json files in <paramref name="appDirectory"/> and registers the
    /// assemblies of every shared framework they reference beyond Microsoft.NETCore.App (which the runner
    /// itself runs on). The installed version with the major the application asks for is preferred, so
    /// its assemblies agree with the Microsoft.Extensions.* copies beside the application; the runner's
    /// own major is the fallback.
    /// </summary>
    private static void RegisterSharedFrameworks(string appDirectory)
    {
        foreach (var (frameworkName, requestedMajor) in ReadAdditionalFrameworks(appDirectory))
        {
            var frameworkDirectory = FindSharedFrameworkDirectory(frameworkName, requestedMajor);
            if (frameworkDirectory is null || !RegisteredFrameworkDirectories.Add(frameworkDirectory))
            {
                continue;
            }

            foreach (var dll in Directory.EnumerateFiles(frameworkDirectory, "*.dll"))
            {
                var name = Path.GetFileNameWithoutExtension(dll);
                if (!FrameworkReferences.Names.Contains(name)
                    && !ProbeRegistry.ContainsKey(name)
                    && IsManagedAssembly(dll)
                    && ProbeRegistry.TryAdd(name, dll))
                {
                    SharedFrameworkNames.Add(name);
                }
            }
        }
    }

    private static bool IsManagedAssembly(string path)
    {
        try
        {
            AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch
        {
            // Native library shipped in the framework folder (e.g. the ASP.NET Core IIS module).
            return false;
        }
    }

    private static IEnumerable<KeyValuePair<string, int?>> ReadAdditionalFrameworks(string appDirectory)
    {
        var names = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(appDirectory, "*.runtimeconfig.json"))
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(
                    File.ReadAllText(file),
                    new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (!document.RootElement.TryGetProperty("runtimeOptions", out var options))
                {
                    continue;
                }

                var frameworks = new List<System.Text.Json.JsonElement>();
                if (options.TryGetProperty("framework", out var single))
                {
                    frameworks.Add(single);
                }

                if (options.TryGetProperty("frameworks", out var many) && many.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    frameworks.AddRange(many.EnumerateArray());
                }

                foreach (var framework in frameworks)
                {
                    if (framework.TryGetProperty("name", out var name)
                        && name.GetString() is { Length: > 0 } value
                        && !value.Equals("Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase))
                    {
                        var major = framework.TryGetProperty("version", out var version)
                            ? ParseFrameworkVersion(version.GetString() ?? string.Empty)?.Major
                            : null;
                        names.TryAdd(value, major);
                    }
                }
            }
            catch
            {
                // Malformed or unreadable runtimeconfig; ignore it.
            }
        }

        return names;
    }

    private static string? FindSharedFrameworkDirectory(string frameworkName, int? requestedMajor)
    {
        // <dotnet root>/shared/Microsoft.NETCore.App/<version>/ -> <dotnet root>/shared/<frameworkName>/
        var runtimeDirectory = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var sharedRoot = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", ".."));
        var frameworkRoot = Path.Combine(sharedRoot, frameworkName);
        if (!Directory.Exists(frameworkRoot))
        {
            return null;
        }

        var installed = Directory.EnumerateDirectories(frameworkRoot)
            .Select(path => (Path: path, Version: ParseFrameworkVersion(Path.GetFileName(path))))
            .Where(item => item.Version is not null)
            .OrderByDescending(item => item.Version)
            .ToList();
        return new[] { requestedMajor, Environment.Version.Major }
            .Where(major => major is not null)
            .Select(major => installed.FirstOrDefault(item => item.Version!.Major == major).Path)
            .FirstOrDefault(path => path is not null);
    }

    private static Version? ParseFrameworkVersion(string directoryName)
    {
        // Strip any prerelease suffix (e.g. 11.0.0-preview.7.x); previews sort below the stable release.
        var core = directoryName.Split('-', 2)[0];
        return Version.TryParse(core, out var version) ? version : null;
    }

    private static IEnumerable<string> NativeProbeDirectories()
    {
        var rid = RuntimeIdentifier();
        foreach (var directory in ProbeDirectories)
        {
            yield return directory;
            var native = Path.Combine(directory, "runtimes", rid, "native");
            if (Directory.Exists(native))
            {
                yield return native;
            }
        }
    }

    private static string SelectRuntimeAsset(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is null)
        {
            return path;
        }

        var fileName = Path.GetFileName(path);
        foreach (var runtimeName in CompatibleRuntimeNames())
        {
            var libDirectory = Path.Combine(directory, "runtimes", runtimeName, "lib");
            if (!Directory.Exists(libDirectory))
            {
                continue;
            }

            var candidate = Directory.EnumerateFiles(libDirectory, fileName, SearchOption.AllDirectories)
                .OrderByDescending(RuntimeAssetScore)
                .FirstOrDefault();
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return path;
    }

    private static IEnumerable<string> CompatibleRuntimeNames()
    {
        yield return RuntimeIdentifier();

        if (OperatingSystem.IsWindows())
        {
            yield return "win";
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "osx";
            yield return "unix";
        }
        else
        {
            yield return "linux";
            yield return "unix";
        }
    }

    private static MetadataReference GetMetadataReference(string path)
    {
        var info = new FileInfo(path);
        if (MetadataByPath.TryGetValue(path, out var cached)
            && cached.Length == info.Length
            && cached.LastWriteTimeUtc == info.LastWriteTimeUtc)
        {
            return cached.Reference;
        }

        var entry = CreateMetadataEntry(path, File.ReadAllBytes(path));
        MetadataByPath[path] = entry;
        return entry.Reference;
    }

    private static MetadataCacheEntry CreateMetadataEntry(string path, byte[] bytes)
    {
        var info = new FileInfo(path);
        return new MetadataCacheEntry(
            info.Length,
            info.LastWriteTimeUtc,
            MetadataReference.CreateFromImage(bytes));
    }

    private sealed record MetadataCacheEntry(
        long Length,
        DateTime LastWriteTimeUtc,
        MetadataReference Reference);

    private static int RuntimeAssetScore(string path)
    {
        var target = Path.GetFileName(Path.GetDirectoryName(path));
        if (target?.StartsWith("net", StringComparison.OrdinalIgnoreCase) != true)
        {
            return 0;
        }

        var version = target[3..].Split('-', 2)[0];
        return Version.TryParse(version, out var parsed) && parsed.Major <= Environment.Version.Major
            ? parsed.Major * 100 + parsed.Minor
            : 0;
    }

    private static string AssemblySimpleName(string path)
    {
        try
        {
            return AssemblyName.GetAssemblyName(path).Name ?? Path.GetFileNameWithoutExtension(path);
        }
        catch
        {
            return Path.GetFileNameWithoutExtension(path);
        }
    }

    private static IEnumerable<string> NativeFileNames(string libraryName)
    {
        yield return libraryName;
        if (OperatingSystem.IsWindows())
        {
            yield return libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? libraryName : libraryName + ".dll";
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return $"lib{libraryName}.dylib";
        }
        else
        {
            yield return $"lib{libraryName}.so";
        }
    }

    private static string RuntimeIdentifier()
    {
        var os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : "linux";
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            Architecture.Arm64 => "arm64",
            Architecture.Arm => "arm",
            _ => "x64",
        };
        return $"{os}-{arch}";
    }
}
