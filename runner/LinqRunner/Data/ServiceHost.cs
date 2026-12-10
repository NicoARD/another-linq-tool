using System.Reflection;
using LinqRunner.Loading;

namespace LinqRunner.Data;

/// <summary>The profile's application configuration and service registrations for one execution.</summary>
public sealed class ServicesRequest
{
    /// <summary>JSON configuration files, layered in order (later files override earlier ones).</summary>
    public IReadOnlyList<string> AppSettings { get; init; } = [];

    /// <summary>Registration methods as <c>Namespace.Type.Method</c>, invoked in order.</summary>
    public IReadOnlyList<string> Configurators { get; init; } = [];

    /// <summary>Take the services from the application's own startup (its entry point) instead of
    /// building a container from <see cref="Configurators"/> alone.</summary>
    public bool Host { get; init; }

    /// <summary>Hosting environment for <see cref="Host"/>; Development when neither this nor the
    /// usual environment variables say otherwise.</summary>
    public string? Environment { get; init; }

    /// <summary>Leave the application's log providers in place under <see cref="Host"/>, so its log lines are printed.</summary>
    public bool KeepLogging { get; init; }

    /// <summary>Content root for <see cref="Host"/>: the folder the application reads appsettings from.</summary>
    public string? ContentRoot { get; init; }

    public bool IsConfigured => Host || AppSettings.Count > 0 || Configurators.Count > 0;
}

/// <summary>
/// Builds the application's service provider from the profile: an <c>IConfiguration</c> from the
/// configured JSON files, then every configured registration method against one <c>IServiceCollection</c>.
/// Like <see cref="DbContextBuilder"/>, everything is reflected over the application's OWN
/// Microsoft.Extensions.* assemblies so service types keep one identity with the user's code.
///
/// When the profile also defines a database (a provider or a context factory), that DbContext is
/// registered LAST. A plain registration appended after the application's own wins on resolve, so the
/// profile's context replaces whatever the application registered, for <c>Db</c> and for every
/// application service that injects the context.
/// </summary>
public sealed partial class ServiceHost : IAsyncDisposable
{
    private const string DiAbstractions = "Microsoft.Extensions.DependencyInjection.Abstractions";
    private const string Di = "Microsoft.Extensions.DependencyInjection";
    private const string ConfigurationAbstractions = "Microsoft.Extensions.Configuration.Abstractions";

    private readonly object root;
    private readonly object scope;

    private ServiceHost(object root, object scope, IServiceProvider services)
    {
        this.root = root;
        this.scope = scope;
        Services = services;
    }

    /// <summary>One registration of the most recently built container, for <c>--describe</c>.</summary>
    public sealed record RegisteredService(Type ServiceType, string Lifetime, Type? ImplementationType);

    /// <summary>What the most recently built container registers. A provider cannot list its services,
    /// so the collection is recorded just before it is built.</summary>
    public static IReadOnlyList<RegisteredService> RegisteredServices { get; private set; } = [];

    private static void Record(object services, Type descriptorType)
    {
        var serviceType = descriptorType.GetProperty("ServiceType")!;
        var lifetime = descriptorType.GetProperty("Lifetime")!;
        var keyed = descriptorType.GetProperty("IsKeyedService");
        var implementationType = descriptorType.GetProperty("ImplementationType")!;
        var implementationInstance = descriptorType.GetProperty("ImplementationInstance")!;
        var recorded = new List<RegisteredService>();
        foreach (var descriptor in (System.Collections.IEnumerable)services)
        {
            var isKeyed = keyed?.GetValue(descriptor) is true;
            recorded.Add(new RegisteredService(
                (Type)serviceType.GetValue(descriptor)!,
                lifetime.GetValue(descriptor)!.ToString()!,
                isKeyed ? null : (Type?)implementationType.GetValue(descriptor) ?? implementationInstance.GetValue(descriptor)?.GetType()));
        }

        RegisteredServices = recorded;
    }

    /// <summary>The scoped provider scripts see as <c>Services</c>; one scope per execution or notebook.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Namespaces scripts need to use <c>Services</c> (GetRequiredService, IConfiguration),
    /// limited to those the application actually ships so the import never fails to bind.</summary>
    public static IEnumerable<string> Imports()
    {
        if (UserAssemblyLoader.LoadByName(DiAbstractions) is not null)
        {
            yield return "Microsoft.Extensions.DependencyInjection";
        }

        if (UserAssemblyLoader.LoadByName(ConfigurationAbstractions) is not null)
        {
            yield return "Microsoft.Extensions.Configuration";
        }
    }

    /// <summary>True when the profile's own database settings replace the application's registration.</summary>
    public static bool OverridesContext(DbContextRequest request) =>
        !string.IsNullOrWhiteSpace(request.FactoryType) || !string.IsNullOrWhiteSpace(request.Provider);

    public static ServiceHost Build(
        ServicesRequest request,
        DbContextRequest dbRequest,
        IReadOnlyList<Assembly> loadedAssemblies)
    {
        if (request.Host)
        {
            return BuildFromEntryPoint(request, dbRequest, loadedAssemblies);
        }

        var configuration = BuildConfiguration(request.AppSettings);

        var collectionType = RequireType("Microsoft.Extensions.DependencyInjection.ServiceCollection", DiAbstractions, Di);
        var descriptorType = RequireType("Microsoft.Extensions.DependencyInjection.ServiceDescriptor", DiAbstractions);
        var services = Activator.CreateInstance(collectionType)!;
        var add = typeof(ICollection<>).MakeGenericType(descriptorType).GetMethod("Add")!;

        if (configuration is not null)
        {
            var configurationType = RequireType("Microsoft.Extensions.Configuration.IConfiguration", ConfigurationAbstractions);
            add.Invoke(services, [InstanceDescriptor(descriptorType, configurationType, configuration)]);
        }

        AddLogging(services);

        foreach (var configurator in request.Configurators)
        {
            InvokeConfigurator(configurator, services, configuration, loadedAssemblies);
        }

        ApplyDatabaseSettings(services, add, descriptorType, dbRequest, loadedAssemblies);
        Record(services, descriptorType);

        var build = RequireType("Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions", Di)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(method => method.Name == "BuildServiceProvider" && method.GetParameters().Length == 1);
        var root = Unwrap(() => build.Invoke(null, [services]))!;
        return CreateScoped(root, (IServiceProvider)root);
    }

    // The script's own database settings go after every application registration, so they win.
    private static void ApplyDatabaseSettings(
        object services,
        MethodInfo add,
        Type descriptorType,
        DbContextRequest dbRequest,
        IReadOnlyList<Assembly> loadedAssemblies)
    {
        if (dbRequest.IsConfigured && OverridesContext(dbRequest))
        {
            AddContextOverride(services, add, descriptorType, dbRequest, loadedAssemblies);
        }
        else if (dbRequest.IsConfigured && dbRequest.BypassQueryFilters)
        {
            BypassQueryFilters(services, descriptorType, dbRequest, loadedAssemblies);
        }
    }

    private static ServiceHost CreateScoped(object root, IServiceProvider rootProvider)
    {
        var scopeFactoryType = RequireType("Microsoft.Extensions.DependencyInjection.IServiceScopeFactory", DiAbstractions);
        var scopeFactory = rootProvider.GetService(scopeFactoryType)
            ?? throw new InvalidOperationException("The service provider has no IServiceScopeFactory.");
        var scope = scopeFactoryType.GetMethod("CreateScope")!.Invoke(scopeFactory, null)!;
        var scoped = (IServiceProvider)RequireType("Microsoft.Extensions.DependencyInjection.IServiceScope", DiAbstractions)
            .GetProperty("ServiceProvider")!
            .GetValue(scope)!;

        return new ServiceHost(root, scope, scoped);
    }

    /// <summary>Resolves the profile's DbContext from the scope, so <c>Db</c> is the same instance the
    /// application's services receive.</summary>
    public object ResolveContext(DbContextRequest request, IReadOnlyList<Assembly> loadedAssemblies)
    {
        var contextType = DbContextBuilder.ResolveContextType(request, loadedAssemblies)
            ?? throw new InvalidOperationException(
                $"DbContext type '{request.Context ?? request.FactoryType}' was not found in the configured assemblies.");

        return Unwrap(() => Services.GetService(contextType))
            ?? throw new InvalidOperationException(
                $"'{contextType.FullName}' is not registered by the profile's services. " +
                "Register it in a configured service method, or select a provider on the profile.");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in new[] { scope, root })
        {
            switch (disposable)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync();
                    break;
                case IDisposable syncDisposable:
                    syncDisposable.Dispose();
                    break;
            }
        }
    }

    private static object? BuildConfiguration(IReadOnlyList<string> appSettings)
    {
        var builderType = FindType("Microsoft.Extensions.Configuration.ConfigurationBuilder", "Microsoft.Extensions.Configuration");
        if (builderType is null)
        {
            if (appSettings.Count == 0)
            {
                return null;
            }

            throw MissingAssembly("Microsoft.Extensions.Configuration", "load appsettings files");
        }

        var builder = Activator.CreateInstance(builderType)!;
        if (appSettings.Count > 0)
        {
            var addJsonFile = FindAddJsonFile();

            foreach (var file in appSettings)
            {
                var path = Path.GetFullPath(file);
                if (!File.Exists(path))
                {
                    throw new FileNotFoundException($"Configuration file '{path}' was not found.", path);
                }

                Unwrap(() => addJsonFile.Invoke(null, [builder, path, false, false]));
            }
        }

        return Unwrap(() => builderType.GetMethod("Build")!.Invoke(builder, null));
    }

    private static MethodInfo FindAddJsonFile() =>
        (FindType("Microsoft.Extensions.Configuration.JsonConfigurationExtensions", "Microsoft.Extensions.Configuration.Json")
            ?? throw MissingAssembly("Microsoft.Extensions.Configuration.Json", "load appsettings files"))
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .First(method =>
        {
            var parameters = method.GetParameters();
            return method.Name == "AddJsonFile" && parameters.Length == 4 && parameters[1].ParameterType == typeof(string);
        });

    // Hosts always provide logging, so application services commonly inject ILogger<T>. No provider is
    // added: log output is discarded unless a configured method adds one.
    private static void AddLogging(object services)
    {
        var addLogging = FindType("Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions", "Microsoft.Extensions.Logging")
            ?.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(method => method.Name == "AddLogging" && method.GetParameters().Length == 1);
        addLogging?.Invoke(null, [services]);
    }

    private static void InvokeConfigurator(
        string configurator,
        object services,
        object? configuration,
        IReadOnlyList<Assembly> loadedAssemblies)
    {
        var separator = configurator.LastIndexOf('.');
        if (separator <= 0 || separator == configurator.Length - 1)
        {
            throw new InvalidOperationException(
                $"Invalid service method '{configurator}'. Use 'Namespace.Type.Method'.");
        }

        var typeName = configurator[..separator];
        var methodName = configurator[(separator + 1)..];
        var type = UserAssemblyLoader.ResolveType(typeName, loadedAssemblies)
            ?? throw new InvalidOperationException($"Service type '{typeName}' was not found in the configured assemblies.");

        var candidates = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(method => method.Name == methodName && !method.IsGenericMethodDefinition)
            .Select(method => (Method: method, Arguments: Bind(method.GetParameters(), services, configuration)))
            .Where(candidate => candidate.Arguments is not null)
            .OrderByDescending(candidate => candidate.Arguments!.Length)
            .ToList();
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                $"'{typeName}.{methodName}' has no public overload whose parameters are only IServiceCollection" +
                (configuration is null ? " (no IConfiguration is available)." : ", IConfiguration, or optional."));
        }

        var (method, arguments) = candidates[0];
        object? target = null;
        if (!method.IsStatic)
        {
            // Startup-style classes: construct with the same bindable arguments.
            var constructor = type.GetConstructors()
                .Select(ctor => (Constructor: ctor, Arguments: Bind(ctor.GetParameters(), services, configuration)))
                .Where(candidate => candidate.Arguments is not null)
                .OrderByDescending(candidate => candidate.Arguments!.Length)
                .FirstOrDefault();
            if (constructor.Constructor is null)
            {
                throw new InvalidOperationException(
                    $"'{typeName}' cannot be constructed to call '{methodName}'. Make the method static, " +
                    "or give the type a constructor taking only IConfiguration.");
            }

            target = Unwrap(() => constructor.Constructor.Invoke(constructor.Arguments));
        }

        Unwrap(() => method.Invoke(target, arguments));
    }

    private static object?[]? Bind(ParameterInfo[] parameters, object services, object? configuration)
    {
        var arguments = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameterType = parameters[i].ParameterType;
            if (parameterType != typeof(object) && parameterType.IsInstanceOfType(services))
            {
                arguments[i] = services;
            }
            else if (parameterType != typeof(object) && configuration is not null && parameterType.IsInstanceOfType(configuration))
            {
                arguments[i] = configuration;
            }
            else if (parameters[i].HasDefaultValue)
            {
                arguments[i] = parameters[i].DefaultValue;
            }
            else
            {
                return null;
            }
        }

        return arguments;
    }

    private static void AddContextOverride(
        object services,
        MethodInfo add,
        Type descriptorType,
        DbContextRequest dbRequest,
        IReadOnlyList<Assembly> loadedAssemblies)
    {
        var contextType = DbContextBuilder.ResolveContextType(dbRequest, loadedAssemblies)
            ?? throw new InvalidOperationException(
                $"DbContext type '{dbRequest.Context ?? dbRequest.FactoryType}' was not found in the configured assemblies.");
        var lifetimeType = RequireType("Microsoft.Extensions.DependencyInjection.ServiceLifetime", DiAbstractions);

        // Also replace the options, so IDbContextFactory<T> and anything injecting the options follow
        // the profile. A custom factory builds its context opaquely, so there are no options to share.
        if (string.IsNullOrWhiteSpace(dbRequest.FactoryType))
        {
            var options = DbContextBuilder.CreateOptions(dbRequest, contextType);
            add.Invoke(services, [InstanceDescriptor(descriptorType, options.GetType(), options)]);
        }

        Func<IServiceProvider, object> factory = _ => DbContextBuilder.Create(dbRequest, loadedAssemblies);
        var scopedDescriptor = descriptorType.GetConstructor([typeof(Type), typeof(Func<IServiceProvider, object>), lifetimeType])!
            .Invoke([contextType, factory, Enum.Parse(lifetimeType, "Scoped")]);
        add.Invoke(services, [scopedDescriptor]);
    }

    /// <summary>
    /// Makes the application's own context ignore global query filters. The interceptor that does this
    /// has to be part of the context's options, so the application's <c>DbContextOptions&lt;TContext&gt;</c>
    /// registration is wrapped: resolve what the application registered, then add the interceptor.
    /// </summary>
    private static void BypassQueryFilters(
        object services,
        Type descriptorType,
        DbContextRequest dbRequest,
        IReadOnlyList<Assembly> loadedAssemblies)
    {
        var contextType = DbContextBuilder.ResolveContextType(dbRequest, loadedAssemblies)
            ?? throw new InvalidOperationException(
                $"DbContext type '{dbRequest.Context}' was not found in the configured assemblies.");
        var optionsType = (UserAssemblyLoader.LoadByName("Microsoft.EntityFrameworkCore")
                ?.GetType("Microsoft.EntityFrameworkCore.DbContextOptions`1")
                ?? throw new InvalidOperationException("Could not locate DbContextOptions<> in the loaded EF Core."))
            .MakeGenericType(contextType);

        var index = -1;
        object? original = null;
        var position = 0;
        foreach (var descriptor in (System.Collections.IEnumerable)services)
        {
            if (Equals(descriptorType.GetProperty("ServiceType")!.GetValue(descriptor), optionsType)
                && descriptorType.GetProperty("IsKeyedService")?.GetValue(descriptor) is not true)
            {
                index = position;
                original = descriptor;
            }

            position++;
        }

        if (original is null)
        {
            throw new InvalidOperationException(
                $"Query filters cannot be bypassed for '{contextType.Name}': the application's services do not register " +
                $"DbContextOptions<{contextType.Name}> (AddDbContext does). A context that configures itself in OnConfiguring " +
                "has no options to extend; set a provider and connection, or call IgnoreQueryFilters() in the query.");
        }

        var instance = descriptorType.GetProperty("ImplementationInstance")!.GetValue(original);
        var implementationFactory = (Func<IServiceProvider, object>?)descriptorType.GetProperty("ImplementationFactory")!.GetValue(original);
        if (instance is null && implementationFactory is null)
        {
            throw new InvalidOperationException(
                $"Query filters cannot be bypassed for '{contextType.Name}': its options are registered in a form that cannot be extended.");
        }

        Func<IServiceProvider, object> factory = provider =>
            DbContextBuilder.WithQueryFilterBypass(instance ?? implementationFactory!(provider), contextType);
        var lifetime = descriptorType.GetProperty("Lifetime")!.GetValue(original)!;
        var replacement = descriptorType.GetConstructor([typeof(Type), typeof(Func<IServiceProvider, object>), lifetime.GetType()])!
            .Invoke([optionsType, factory, lifetime]);
        typeof(IList<>).MakeGenericType(descriptorType).GetProperty("Item")!.SetValue(services, replacement, [index]);
    }

    // Constructors are selected by exact signature: the keyed-service overloads also accept these arguments.
    private static object InstanceDescriptor(Type descriptorType, Type serviceType, object instance) =>
        descriptorType.GetConstructor([typeof(Type), typeof(object)])!.Invoke([serviceType, instance]);

    private static Type? FindType(string fullName, params string[] assemblyNames)
    {
        foreach (var assemblyName in assemblyNames)
        {
            if (UserAssemblyLoader.LoadByName(assemblyName)?.GetType(fullName) is { } type)
            {
                return type;
            }
        }

        return null;
    }

    private static Type RequireType(string fullName, params string[] assemblyNames) =>
        FindType(fullName, assemblyNames) ?? throw MissingAssembly(assemblyNames[0], "configure services");

    private static InvalidOperationException MissingAssembly(string assemblyName, string purpose) => new(
        $"'{assemblyName}' is required to {purpose} but is not available beside your application DLLs. " +
        "Reference the application's output folder, or add the package to the profile.");

    // Reflection wraps the application's own exception; surface that one.
    private static object? Unwrap(Func<object?> invoke)
    {
        try
        {
            return invoke();
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
