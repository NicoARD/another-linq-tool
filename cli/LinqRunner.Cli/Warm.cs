using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LinqRunner.Results;
using Newtonsoft.Json;

namespace LinqRunner.Cli;

/// <summary>
/// Warm runs. Most of a run's time goes into starting the compiler and loading the application's
/// assemblies, and none of that changes from one run to the next. So the first run for a set of
/// assemblies leaves a background process behind with all of it loaded, and later runs hand their
/// script to that process.
///
/// What keeps this from leaking:
/// - one process per set of assemblies, and it ends by itself after a period without work;
/// - it ends as soon as a build changes one of its assemblies, since loaded code cannot be replaced;
/// - it ends after a number of runs or above a memory size, since compiled scripts are never unloaded;
/// - only a few are kept alive at once; starting another ends the one unused for longest;
/// - the application's services are still built anew for every script, exactly as in a cold run,
///   so nothing an application keeps in its container carries over. Static fields do.
/// The pipe is open to the current user only: whoever can connect can run code as this user.
/// </summary>
internal static class Warm
{
    private const int MaxRuns = 200;
    private const long MaxMemoryBytes = 1536L * 1024 * 1024;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerSettings Json = new()
    {
        NullValueHandling = NullValueHandling.Ignore,
        ObjectCreationHandling = ObjectCreationHandling.Replace,
        Formatting = Formatting.None,
    };

    private sealed class Message
    {
        public string Command { get; set; } = "run"; // run | ping | shutdown
        public RunRequest? Run { get; set; }
        public Dictionary<string, string>? Environment { get; set; }
    }

    private sealed class Reply
    {
        public string Status { get; set; } = "ok"; // ok | busy | stale
        public ExecuteResult? Result { get; set; }

        /// <summary>What the run wrote to standard error outside the script, such as a failed startup's output.</summary>
        public string? ErrorOutput { get; set; }
        public ServerInfo? Info { get; set; }
    }

    internal sealed class ServerInfo
    {
        public string Key { get; set; } = string.Empty;
        public int ProcessId { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime LastUsedUtc { get; set; }
        public int Runs { get; set; }
        public long MemoryBytes { get; set; }
        public string? Assembly { get; set; }
    }

    /// <summary>The outcome of asking for a warm run. A null result means "run it in this process instead".</summary>
    internal sealed record Outcome(ExecuteResult? Result, string? ErrorOutput, string Note);

    private static string Folder
    {
        get
        {
            var folder = Environment.GetEnvironmentVariable("LINQRUNNER_SERVER_HOME") is { Length: > 0 } home
                ? home
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "linqrunner", "servers");
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    private static string InfoFile(string key) => Path.Combine(Folder, key + ".json");

    // The folder is part of the name so that processes recorded in different folders never share a pipe.
    private static string PipeName(string key) =>
        "linqrunner-" + key + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Folder.ToUpperInvariant())))[..8].ToLowerInvariant();

    private static TimeSpan IdleTimeout =>
        double.TryParse(Environment.GetEnvironmentVariable("LINQRUNNER_SERVER_IDLE"), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromMinutes(10);

    private static int MaxServers =>
        int.TryParse(Environment.GetEnvironmentVariable("LINQRUNNER_SERVER_MAX"), out var max) && max > 0 ? max : 4;

    public static bool Disabled =>
        Environment.GetEnvironmentVariable("LINQRUNNER_NO_SERVER") is { Length: > 0 } value && value != "0";

    // One process holds one set of assemblies: loaded code stays for the life of a process, so two
    // applications (or two versions of a package) must not meet in one. This build of the tool is part
    // of the key, so an updated tool never talks to a process started by the old one.
    private static string Key(RunRequest request)
    {
        var text = new StringBuilder()
            .Append(typeof(Warm).Assembly.ManifestModule.ModuleVersionId).Append('|')
            .Append(typeof(Scripting.ScriptExecutor).Assembly.ManifestModule.ModuleVersionId).Append('|')
            .Append(Environment.Version).Append('|')
            .Append(request.Db.EfCoreVersion).Append('|');
        foreach (var path in request.Assemblies.Select(path => path.ToUpperInvariant()).Order(StringComparer.Ordinal))
        {
            text.Append(path).Append('|');
        }

        foreach (var package in request.Packages.Order(StringComparer.OrdinalIgnoreCase))
        {
            text.Append(package.ToUpperInvariant()).Append('|');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..20].ToLowerInvariant();
    }

    // Every DLL beside the referenced ones: a project's own references are built into the same folder.
    private static string Stamp(IEnumerable<string> assemblies)
    {
        var text = new StringBuilder();
        foreach (var folder in assemblies.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (folder is null || !Directory.Exists(folder))
            {
                continue;
            }

            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.dll").OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
            {
                text.Append(file.FullName).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('|').Append(file.Length).Append('\n');
            }
        }

        return text.ToString();
    }

    // ---------------------------------------------------------------- the caller's side

    public static async Task<Outcome> TryRunAsync(RunRequest request, CancellationToken cancellationToken)
    {
        string key;
        try
        {
            key = Key(request);
        }
        catch (Exception ex)
        {
            return new Outcome(null, null, $"not used ({ex.Message})");
        }

        var note = "reused";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            NamedPipeClientStream? pipe = null;
            try
            {
                pipe = File.Exists(InfoFile(key)) ? await ConnectAsync(key, 200, cancellationToken) : null;
                if (pipe is null)
                {
                    MakeRoom(key);
                    if (!Start(key))
                    {
                        return new Outcome(null, null, "could not be started");
                    }

                    note = "started";
                    var waited = Stopwatch.StartNew();
                    while (pipe is null && waited.Elapsed < StartTimeout)
                    {
                        pipe = await ConnectAsync(key, 100, cancellationToken);
                    }

                    if (pipe is null)
                    {
                        return new Outcome(null, null, "did not answer in time");
                    }
                }

                var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                    .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value ?? string.Empty);
                Reply? reply;
                try
                {
                    await WriteAsync(pipe, new Message { Run = request, Environment = environment }, cancellationToken);
                }
                catch (IOException)
                {
                    // Nothing was handed over, so running here instead cannot run the script twice.
                    return new Outcome(null, null, "went away");
                }

                try
                {
                    reply = await ReadAsync<Reply>(pipe, cancellationToken);
                }
                catch (IOException)
                {
                    reply = null;
                }

                switch (reply?.Status)
                {
                    case "ok" when reply.Result is not null:
                        return new Outcome(reply.Result, reply.ErrorOutput, note);
                    case "busy":
                        return new Outcome(null, null, "busy with another script");
                    case "stale":
                        // A build replaced its assemblies; it is ending. Start a fresh one.
                        pipe.Dispose();
                        await WaitForExitAsync(key, cancellationToken);
                        continue;
                    default:
                        // The script was handed over and may have run in part, so it is not run again here.
                        return new Outcome(
                            new ExecuteResult
                            {
                                Status = "infrastructureError",
                                Error = new ErrorInfo
                                {
                                    Type = "LinqRunner.BackgroundProcessEnded",
                                    Message = "The background process ended before the script finished (a script that exits or crashes the process does this). " +
                                        "Nothing was returned. Use --no-server to run the script in the foreground.",
                                },
                            },
                            null,
                            note);
                }
            }
            catch (OperationCanceledException)
            {
                // Closing the pipe tells the background process to cancel the script.
                return new Outcome(new ExecuteResult { Status = "cancelled" }, null, note);
            }
            finally
            {
                pipe?.Dispose();
            }
        }

        return new Outcome(null, null, "kept restarting");
    }

    public static async Task<int> StatusAsync()
    {
        var servers = await ListAsync();
        if (servers.Count == 0)
        {
            Console.WriteLine("No background processes.");
            return 0;
        }

        foreach (var server in servers)
        {
            var idle = DateTime.UtcNow - server.LastUsedUtc;
            Console.WriteLine(
                $"pid {server.ProcessId}  {server.MemoryBytes / (1024 * 1024)} MB  {server.Runs} runs  " +
                $"idle {(int)idle.TotalMinutes}m{idle.Seconds:00}s  {server.Assembly ?? "(no assemblies)"}");
        }

        Console.WriteLine($"Each ends after {IdleTimeout.TotalMinutes:0.#} minutes without work. 'linqrunner server stop' ends them now.");
        return 0;
    }

    public static async Task<int> StopAsync()
    {
        var stopped = 0;
        foreach (var file in Directory.GetFiles(Folder, "*.json"))
        {
            if (await StopAsync(Path.GetFileNameWithoutExtension(file)))
            {
                stopped++;
            }
        }

        Console.WriteLine(stopped == 0 ? "No background processes." : $"Stopped {stopped} background process{(stopped == 1 ? string.Empty : "es")}.");
        return 0;
    }

    private static async Task<bool> StopAsync(string key)
    {
        using var pipe = await ConnectAsync(key, 300, CancellationToken.None);
        if (pipe is null)
        {
            TryDelete(InfoFile(key));
            return false;
        }

        try
        {
            await WriteAsync(pipe, new Message { Command = "shutdown" }, CancellationToken.None);
            await ReadAsync<Reply>(pipe, CancellationToken.None);
        }
        catch (IOException)
        {
        }

        await WaitForExitAsync(key, CancellationToken.None);
        return true;
    }

    private static async Task<List<ServerInfo>> ListAsync()
    {
        var servers = new List<ServerInfo>();
        foreach (var file in Directory.GetFiles(Folder, "*.json"))
        {
            var key = Path.GetFileNameWithoutExtension(file);
            using var pipe = await ConnectAsync(key, 300, CancellationToken.None);
            if (pipe is null)
            {
                // Left behind by a process that was killed.
                TryDelete(file);
                continue;
            }

            try
            {
                await WriteAsync(pipe, new Message { Command = "ping" }, CancellationToken.None);
                if ((await ReadAsync<Reply>(pipe, CancellationToken.None))?.Info is { } info)
                {
                    servers.Add(info);
                }
            }
            catch (IOException)
            {
            }
        }

        return servers;
    }

    // Keep only a few alive: each holds an application in memory.
    private static void MakeRoom(string key)
    {
        try
        {
            var others = new DirectoryInfo(Folder).GetFiles("*.json")
                .Where(file => Path.GetFileNameWithoutExtension(file.Name) != key)
                .OrderBy(file => file.LastWriteTimeUtc)
                .ToList();
            for (var index = 0; index <= others.Count - MaxServers; index++)
            {
                StopAsync(Path.GetFileNameWithoutExtension(others[index].Name)).GetAwaiter().GetResult();
            }
        }
        catch (Exception)
        {
            // Tidying up must never fail a run.
        }
    }

    private static async Task<NamedPipeClientStream?> ConnectAsync(string key, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", PipeName(key), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeoutMilliseconds, cancellationToken);
            return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            pipe.Dispose();
            if (ex is not TimeoutException)
            {
                await Task.Delay(50, cancellationToken);
            }

            return null;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static async Task WaitForExitAsync(string key, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (File.Exists(InfoFile(key)) && waited.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(25, cancellationToken);
        }
    }

    private static async Task WriteAsync(Stream pipe, object value, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value, Json) + "\n");
        await pipe.WriteAsync(bytes, cancellationToken);
        await pipe.FlushAsync(cancellationToken);
    }

    // One JSON document per line. Read byte by byte into a buffer: a StreamReader would read ahead and
    // could not be handed the same pipe twice.
    private static async Task<T?> ReadAsync<T>(Stream pipe, CancellationToken cancellationToken)
        where T : class
    {
        var line = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await pipe.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return null;
            }

            line.Write(buffer, 0, read);
            if (buffer[read - 1] == (byte)'\n')
            {
                return JsonConvert.DeserializeObject<T>(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), Json);
            }
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception)
        {
        }
    }

    // ---------------------------------------------------------------- starting the process

    // The process must outlive this one and must not hold this one's output open: a caller that
    // reads our output to the end (a script, an agent's shell) would otherwise wait for it too.
    private static bool Start(string key)
    {
        try
        {
            var executable = Environment.ProcessPath!;
            List<string> arguments = ["server", "run", key];
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                arguments.Insert(0, Assembly.GetEntryAssembly()!.Location);
            }

            if (OperatingSystem.IsWindows())
            {
                return StartWindows(executable, arguments);
            }

            using var process = Process.Start(new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Folder,
            });
            return process is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Process.Start always lets the child inherit handles on Windows, which is exactly what must not
    // happen here, so the process is created directly.
    private static bool StartWindows(string executable, List<string> arguments)
    {
        const uint CreateNewProcessGroup = 0x00000200, CreateUnicodeEnvironment = 0x00000400, CreateNoWindow = 0x08000000;
        var commandLine = new StringBuilder(string.Join(" ", new[] { executable }.Concat(arguments).Select(argument => "\"" + argument + "\"")));
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcessW(
                null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CreateNewProcessGroup | CreateUnicodeEnvironment | CreateNoWindow,
                IntPtr.Zero, Folder, ref startup, out var created))
        {
            return false;
        }

        CloseHandle(created.Thread);
        CloseHandle(created.Process);
        return true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr Reserved3, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    // ---------------------------------------------------------------- the background process

    public static async Task<int> ServeAsync(string key)
    {
        var home = Folder;
        Environment.CurrentDirectory = home;

        // Held for the life of the process: a second process for the same key finds it taken and leaves.
        // The one it replaces may still be on its way out, hence the short wait.
        FileStream? claim = null;
        for (var waited = Stopwatch.StartNew(); claim is null;)
        {
            try
            {
                claim = new FileStream(Path.Combine(home, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (waited.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(50);
            }
            catch (IOException)
            {
                return 0;
            }
        }

        var info = new ServerInfo { Key = key, ProcessId = Environment.ProcessId, StartedUtc = DateTime.UtcNow, LastUsedUtc = DateTime.UtcNow };
        var busy = 0;
        string? loadedStamp = null;
        var idle = IdleTimeout;

        void Save()
        {
            info.MemoryBytes = Process.GetCurrentProcess().PrivateMemorySize64;
            try
            {
                File.WriteAllText(InfoFile(key), JsonConvert.SerializeObject(info, Json));
            }
            catch (IOException)
            {
            }
        }

        void Leave()
        {
            TryDelete(InfoFile(key));
            claim.Dispose();
            Environment.Exit(0);
        }

        Save();

        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(5000, idle.TotalMilliseconds / 4)));
                if (Volatile.Read(ref busy) == 0 && DateTime.UtcNow - info.LastUsedUtc > idle)
                {
                    Leave();
                }
            }
        });

        async Task HandleAsync(NamedPipeServerStream pipe)
        {
            var leave = false;
            try
            {
                var message = await ReadAsync<Message>(pipe, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                switch (message?.Command)
                {
                    case "ping":
                        info.MemoryBytes = Process.GetCurrentProcess().PrivateMemorySize64;
                        await WriteAsync(pipe, new Reply { Info = info }, CancellationToken.None);
                        return;

                    case "shutdown":
                        await WriteAsync(pipe, new Reply(), CancellationToken.None);
                        leave = true;
                        return;

                    case "run" when message.Run is { } run:
                        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
                        {
                            await WriteAsync(pipe, new Reply { Status = "busy" }, CancellationToken.None);
                            return;
                        }

                        try
                        {
                            var stamp = Stamp(run.Assemblies);
                            loadedStamp ??= stamp;
                            if (stamp != loadedStamp)
                            {
                                await WriteAsync(pipe, new Reply { Status = "stale" }, CancellationToken.None);
                                leave = true;
                                return;
                            }

                            info.Assembly ??= run.Assemblies.FirstOrDefault();
                            var reply = await RunAsync(pipe, run, message.Environment);
                            info.Runs++;
                            info.LastUsedUtc = DateTime.UtcNow;
                            Save();

                            // Compiled scripts stay loaded for good, so a long-lived process is replaced now and then.
                            leave = info.Runs >= MaxRuns || info.MemoryBytes > MaxMemoryBytes;
                            await WriteAsync(pipe, reply, CancellationToken.None);
                        }
                        finally
                        {
                            Environment.CurrentDirectory = home;

                            // On the way out it stays "busy", so a caller arriving now runs its script itself.
                            if (!leave)
                            {
                                Volatile.Write(ref busy, 0);
                            }
                        }

                        return;
                }
            }
            catch (Exception)
            {
                // A caller that went away, or sent something unreadable. The next one is served as usual.
            }
            finally
            {
                pipe.Dispose();
                if (leave)
                {
                    Leave();
                }
            }
        }

        while (true)
        {
            var pipe = new NamedPipeServerStream(
                PipeName(key), PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync();
            }
            catch (IOException)
            {
                pipe.Dispose();
                continue;
            }

            _ = Task.Run(() => HandleAsync(pipe));
        }
    }

    private static async Task<Reply> RunAsync(NamedPipeServerStream pipe, RunRequest run, Dictionary<string, string>? environment)
    {
        // The application reads its settings from the environment, so each run sees its caller's.
        if (environment is not null)
        {
            foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name => !environment.ContainsKey(name)).ToList())
            {
                TrySetEnvironment(name, null);
            }

            foreach (var (name, value) in environment)
            {
                if (Environment.GetEnvironmentVariable(name) != value)
                {
                    TrySetEnvironment(name, value);
                }
            }
        }

        // The caller closing the pipe (Ctrl+C) cancels the script. Code that never looks at the
        // cancellation cannot be stopped, so the process then ends, as a foreground run would.
        using var cancellation = new CancellationTokenSource();
        var finished = new TaskCompletionSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await pipe.ReadAsync(new byte[1]);
            }
            catch (Exception)
            {
            }

            if (!finished.Task.IsCompleted)
            {
                cancellation.Cancel();
                if (await Task.WhenAny(finished.Task, Task.Delay(TimeSpan.FromSeconds(2))) != finished.Task)
                {
                    Environment.Exit(0);
                }
            }
        });

        var originalError = Console.Error;
        var errorOutput = new StringWriter();
        Console.SetError(TextWriter.Synchronized(errorOutput));
        try
        {
            var result = await run.RunAsync(cancellation.Token);
            return new Reply { Result = result, ErrorOutput = errorOutput.ToString() is { Length: > 0 } text ? text : null };
        }
        finally
        {
            finished.TrySetResult();
            Console.SetError(originalError);
        }
    }

    private static void TrySetEnvironment(string name, string? value)
    {
        try
        {
            Environment.SetEnvironmentVariable(name, value);
        }
        catch (Exception)
        {
        }
    }
}
