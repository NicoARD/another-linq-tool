using System.Diagnostics;
using System.Reflection;

namespace LinqRunner.Data;

/// <summary>
/// Builds the services from the application's own startup instead of from named registration methods.
/// The application's entry point is run until it has built its host, which is then taken and the entry
/// point abandoned, so the web server and hosted services never start. This is the technique
/// <c>dotnet ef</c> and <c>WebApplicationFactory</c> use: the hosting libraries announce
/// <c>HostBuilding</c> and <c>HostBuilt</c> on a diagnostic listener for exactly this purpose.
/// </summary>
public sealed partial class ServiceHost
{
    private const string HostingAbstractions = "Microsoft.Extensions.Hosting.Abstractions";
    private static readonly TimeSpan HostTimeout = TimeSpan.FromSeconds(60);

    private static ServiceHost BuildFromEntryPoint(
        ServicesRequest request,
        DbContextRequest dbRequest,
        IReadOnlyList<Assembly> loadedAssemblies)
    {
        var application = loadedAssemblies.FirstOrDefault(assembly => assembly.EntryPoint is not null)
            ?? throw new InvalidOperationException(
                "@host needs the application itself: none of the referenced assemblies has an entry point (Program.Main). " +
                "Reference the application's project, or name its registration methods with @service.");
        var entryPoint = application.EntryPoint!;

        ApplyHostEnvironment(request, application);

        Exception? configureFailure = null;
        using var listener = new HostListener(builder =>
        {
            try
            {
                ConfigureHostBuilder(builder, request, dbRequest, loadedAssemblies);
            }
            catch (Exception ex)
            {
                configureFailure = ex;
                throw;
            }
        });
        listener.Start();

        // The application writes to the console while it starts (banners, bootstrap loggers). Keep that
        // out of the script's result: it is held back and shown only if startup fails, or sent to
        // standard error when the application's logging was asked for.
        var originalOut = Console.Out;
        var startupOutput = new StringWriter();
        Console.SetOut(request.KeepLogging ? Console.Error : TextWriter.Synchronized(startupOutput));
        Exception? startupFailure = null;
        var finished = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                var arguments = entryPoint.GetParameters().Length == 0 ? null : new object?[] { Array.Empty<string>() };
                if (entryPoint.Invoke(null, arguments) is Task task)
                {
                    task.GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                startupFailure = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            }
            finally
            {
                finished.Set();
            }
        })
        {
            IsBackground = true,
            Name = "linqrunner application startup",
        };

        try
        {
            thread.Start();
            var completed = WaitHandle.WaitAny([listener.HostBuilt.WaitHandle, finished.WaitHandle], HostTimeout);
            if (listener.Host is null && completed != WaitHandle.WaitTimeout)
            {
                // The entry point may have finished in the instant after the host was announced.
                listener.HostBuilt.Wait(TimeSpan.FromMilliseconds(200));
            }

            if (listener.Host is { } host)
            {
                if (!request.KeepLogging)
                {
                    SilenceStaticLoggers();
                }

                var rootProvider = (IServiceProvider)(HostInterface(host, "IHost").GetProperty("Services")!.GetValue(host)
                    ?? throw new InvalidOperationException("The application's host has no service provider."));
                return CreateScoped(host, rootProvider);
            }

            // Startup failed: what the application printed on the way is now worth reading.
            Console.Error.Write(startupOutput.ToString());

            if (configureFailure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(configureFailure).Throw();
            }

            var name = application.GetName().Name;
            throw completed == WaitHandle.WaitTimeout
                ? new TimeoutException($"'{name}' did not build its host within {HostTimeout.TotalSeconds:0} seconds.")
                : startupFailure is not null
                    ? new InvalidOperationException(
                        $"'{name}' failed during startup, before its host was built: {startupFailure.GetType().Name}: {startupFailure.Message}",
                        startupFailure)
                    : new InvalidOperationException(
                        $"'{name}' ran to the end without building a host (Host.CreateApplicationBuilder, WebApplication.CreateBuilder, or " +
                        "Host.CreateDefaultBuilder followed by Build). Name its registration methods with @service instead.");
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    // The host reads these when it is created. An application started from here has this tool as its
    // entry assembly and the shell's folder as its content root, so say what `dotnet run` would imply.
    private static void ApplyHostEnvironment(ServicesRequest request, Assembly application)
    {
        static void Set(string key, string value, bool overwrite)
        {
            foreach (var prefix in new[] { "DOTNET_", "ASPNETCORE_" })
            {
                if (overwrite || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(prefix + key)))
                {
                    Environment.SetEnvironmentVariable(prefix + key, value);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(request.Environment))
        {
            Set("ENVIRONMENT", request.Environment, overwrite: true);
        }
        else if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")))
        {
            Set("ENVIRONMENT", "Development", overwrite: true);
        }

        Set("APPLICATIONNAME", application.GetName().Name!, overwrite: true);
        if (!string.IsNullOrWhiteSpace(request.ContentRoot))
        {
            Set("CONTENTROOT", request.ContentRoot, overwrite: false);
        }
    }

    /// <summary>Runs inside the application's <c>Build()</c>, after its own registrations: extra settings
    /// files, extra registration methods, then the script's database settings, which therefore win.</summary>
    private static void ConfigureHostBuilder(
        object builder,
        ServicesRequest request,
        DbContextRequest dbRequest,
        IReadOnlyList<Assembly> loadedAssemblies)
    {
        var hostBuilder = HostInterface(builder, "IHostBuilder");

        if (request.AppSettings.Count > 0)
        {
            var addJsonFile = FindAddJsonFile();
            Register(builder, hostBuilder, "ConfigureAppConfiguration", (_, configurationBuilder) =>
            {
                foreach (var file in request.AppSettings)
                {
                    Unwrap(() => addJsonFile.Invoke(null, [configurationBuilder, Path.GetFullPath(file), false, false]));
                }
            });
        }

        Register(builder, hostBuilder, "ConfigureServices", (context, services) =>
        {
            var descriptorType = RequireType("Microsoft.Extensions.DependencyInjection.ServiceDescriptor", DiAbstractions);
            var add = typeof(ICollection<>).MakeGenericType(descriptorType).GetMethod("Add")!;
            var configuration = context.GetType().GetProperty("Configuration")?.GetValue(context);

            if (!request.KeepLogging)
            {
                RemoveLogging(services, descriptorType, add);
            }

            foreach (var configurator in request.Configurators)
            {
                InvokeConfigurator(configurator, services, configuration, loadedAssemblies);
            }

            ApplyDatabaseSettings(services, add, descriptorType, dbRequest, loadedAssemblies);
            Record(services, descriptorType);
        });
    }

    // A real host logs to the console, which would bury the script's result under the application's
    // log lines. ILogger<T> still resolves; it just has nowhere to write. Removing the providers is
    // enough for the built-in logging. A library that replaces the logger factory (Serilog's UseSerilog,
    // NLog) keeps its own sinks, so the factory is replaced by one that discards, and so is Serilog's own
    // ILogger service for the classes that inject it directly.
    private static void RemoveLogging(object services, Type descriptorType, MethodInfo add)
    {
        var serviceType = descriptorType.GetProperty("ServiceType")!;
        var removeAt = typeof(IList<>).MakeGenericType(descriptorType).GetMethod("RemoveAt")!;
        var instanceConstructor = descriptorType.GetConstructor([typeof(Type), typeof(object)])!;
        var descriptors = ((System.Collections.IEnumerable)services).Cast<object>().ToList();
        var replacements = new Dictionary<Type, object>();
        for (var index = descriptors.Count - 1; index >= 0; index--)
        {
            var type = (Type)serviceType.GetValue(descriptors[index])!;
            switch (type.FullName)
            {
                case "Microsoft.Extensions.Logging.ILoggerProvider":
                    removeAt.Invoke(services, [index]);
                    break;
                case "Microsoft.Extensions.Logging.ILoggerFactory":
                    removeAt.Invoke(services, [index]);
                    if (type.Assembly.GetType("Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory")
                        ?.GetField("Instance")?.GetValue(null) is { } nullFactory)
                    {
                        replacements[type] = nullFactory;
                    }

                    break;
                case "Serilog.ILogger" when SilentSerilogLogger(type.Assembly) is { } silent:
                    removeAt.Invoke(services, [index]);
                    replacements[type] = silent;
                    break;
            }
        }

        foreach (var (type, instance) in replacements)
        {
            add.Invoke(services, [instanceConstructor.Invoke([type, instance])]);
        }
    }

    // Code that logs through Serilog's static Log class writes wherever the application's startup
    // pointed it, usually the console.
    private static void SilenceStaticLoggers()
    {
        try
        {
            var serilog = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == "Serilog");
            if (serilog is not null && SilentSerilogLogger(serilog) is { } silent)
            {
                serilog.GetType("Serilog.Log")?.GetProperty("Logger")?.SetValue(null, silent);
            }
        }
        catch
        {
            // Quieter output is a convenience; never fail a run over it.
        }
    }

    // A logger with no sinks.
    private static object? SilentSerilogLogger(Assembly serilog)
    {
        try
        {
            var configuration = serilog.GetType("Serilog.LoggerConfiguration");
            return configuration?.GetMethod("CreateLogger", Type.EmptyTypes)?.Invoke(Activator.CreateInstance(configuration), null);
        }
        catch
        {
            return null;
        }
    }

    // IHostBuilder.ConfigureX(Action<HostBuilderContext, T>): the delegate type belongs to the
    // application's own hosting assembly, so it is closed over those types at run time.
    private static void Register(object builder, Type hostBuilder, string methodName, Action<object, object> body)
    {
        var method = hostBuilder.GetMethods().First(candidate =>
            candidate.Name == methodName
            && candidate.GetParameters() is [var parameter]
            && parameter.ParameterType.IsGenericType
            && parameter.ParameterType.GetGenericArguments().Length == 2);
        var actionType = method.GetParameters()[0].ParameterType;
        var relay = typeof(Relay).GetMethod(nameof(Relay.Invoke))!.MakeGenericMethod(actionType.GetGenericArguments());
        Unwrap(() => method.Invoke(builder, [Delegate.CreateDelegate(actionType, new Relay(body), relay)]));
    }

    private sealed class Relay(Action<object, object> body)
    {
        public void Invoke<TContext, TTarget>(TContext context, TTarget target) => body(context!, target!);
    }

    private static Type HostInterface(object instance, string name) =>
        instance.GetType().GetInterfaces().FirstOrDefault(type => type.FullName == "Microsoft.Extensions.Hosting." + name)
        ?? throw new InvalidOperationException($"The application's host does not implement {name}.");

    /// <summary>Listens for the hosting libraries' announcements and stops the entry point once the host exists.</summary>
    private sealed class HostListener(Action<object> configure)
        : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly List<IDisposable> subscriptions = [];
        private bool disposed;

        public ManualResetEventSlim HostBuilt { get; } = new();

        public object? Host { get; private set; }

        public void Start() => subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.Extensions.Hosting")
            {
                subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (disposed || Host is not null)
            {
                return;
            }

            if (value.Key == "HostBuilding" && value.Value is not null)
            {
                configure(value.Value);
            }
            else if (value.Key == "HostBuilt" && value.Value is not null)
            {
                Host = value.Value;
                HostBuilt.Set();

                // Unwinds the application's entry point out of Build(), so nothing after it runs.
                var aborted = FindType("Microsoft.Extensions.Hosting.HostAbortedException", HostingAbstractions);
                throw aborted is null
                    ? new OperationCanceledException("The host was taken by linqrunner.")
                    : (Exception)Activator.CreateInstance(aborted)!;
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            disposed = true;
            foreach (var subscription in subscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
