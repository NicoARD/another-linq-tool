using TestModel;

namespace TestApp;

public record GreetCustomer(int CustomerId);

/// <summary>A request handler with the usual dependencies: the context, configuration, and the environment.</summary>
public class GreetCustomerHandler(
    TestDbContext db,
    IConfiguration configuration,
    IHostEnvironment environment,
    ILogger<GreetCustomerHandler> logger,
    Serilog.ILogger serilog)
{
    public string Handle(GreetCustomer request)
    {
        logger.LogInformation("Greeting customer {CustomerId}", request.CustomerId);
        serilog.Information("Greeting through the Serilog logger");
        Serilog.Log.Information("Greeting through the static Serilog logger");
        db.Database.EnsureCreated();
        var customer = db.Customers.Single(candidate => candidate.Id == request.CustomerId);
        return $"{configuration["Greeting"]}, {customer.Name} ({environment.EnvironmentName})";
    }
}

public class DefaultComparer<T> : IComparer<T>
{
    public int Compare(T? x, T? y) => Comparer<T>.Default.Compare(x, y);
}

public static class StartupMarker
{
    public static bool RanPastBuild { get; set; }
}
