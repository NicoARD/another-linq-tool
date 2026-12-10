using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace TestModel;

/// <summary>
/// Stand-in for an application's composition root: the kind of <c>AddXyz(IServiceCollection, IConfiguration)</c>
/// method a profile points at so scripts can resolve the application's own services.
/// </summary>
public static class ServiceRegistration
{
    public static IServiceCollection AddTestModel(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<TestDbContext>(options =>
            options.UseSqlite(configuration.GetConnectionString("Default")));
        services.AddScoped<CustomerService>();
        return services;
    }
}

/// <summary>An application service that depends on the DbContext and on configuration.</summary>
public class CustomerService(TestDbContext db, IConfiguration configuration)
{
    public string Greeting => configuration["Greeting"] ?? "(none)";

    /// <summary>The data source this service's context is connected to.</summary>
    public string DataSource => db.Database.GetDbConnection().DataSource;

    public bool SharesContextWith(TestDbContext other) => ReferenceEquals(db, other);

    public List<string> ActiveNames()
    {
        db.Database.EnsureCreated();
        return db.Customers.Where(customer => customer.IsActive).Select(customer => customer.Name).ToList();
    }
}
