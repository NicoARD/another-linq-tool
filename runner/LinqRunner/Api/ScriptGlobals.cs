namespace LinqRunner.Api;

/// <summary>
/// The script host object. Its public members are available unqualified inside scripts. This base is
/// the host for profiles that configure application services without a database.
/// </summary>
public class ScriptGlobals
{
    private IServiceProvider? services;

    /// <summary>The application's scoped service provider, built from the profile's service methods.</summary>
    public IServiceProvider Services => services
        ?? throw new InvalidOperationException(
            "The active profile configures no services. Add appsettings files or service methods to the profile.");

    internal void Attach(IServiceProvider? provider) => services = provider;
}

/// <summary>
/// The host for database profiles, so a script can write <c>Db.Customers.Where(...)</c> directly.
/// <typeparamref name="TContext"/> is the user's concrete DbContext type (known only at runtime), so
/// this is closed generically per profile.
/// </summary>
public class ScriptGlobals<TContext> : ScriptGlobals
{
    public TContext Db = default!;
}
