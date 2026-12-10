using TestModel;

namespace TestApp;

public record GreetCustomer(int CustomerId);

/// <summary>A request handler with the usual dependencies: the context, configuration, and the environment.</summary>
public class GreetCustomerHandler(TestDbContext db, IConfiguration configuration, IHostEnvironment environment)
{
    public string Handle(GreetCustomer request)
    {
        db.Database.EnsureCreated();
        var customer = db.Customers.Single(candidate => candidate.Id == request.CustomerId);
        return $"{configuration["Greeting"]}, {customer.Name} ({environment.EnvironmentName})";
    }
}

public static class StartupMarker
{
    public static bool RanPastBuild { get; set; }
}
