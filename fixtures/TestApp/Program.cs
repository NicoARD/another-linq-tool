using Microsoft.EntityFrameworkCore;
using Serilog;
using TestApp;
using TestModel;

// A small web application whose services are registered inline, the way most minimal-API apps are.
// It exercises @host: scripts get this container without the application offering a registration method.
// Logging set up the way many real services do it: a bootstrap logger, then Serilog as the logging
// factory with a console sink. Under @host none of it may reach the script's output.
Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger();
Log.Warning("TestApp is starting");

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog((context, services, configuration) => configuration.WriteTo.Console());

builder.Services.AddDbContext<TestDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddScoped<CustomerService>();
builder.Services.AddScoped<GreetCustomerHandler>();

var app = builder.Build();

// Nothing from here on may run under @host: the host is taken as soon as it is built.
StartupMarker.RanPastBuild = true;

app.MapGet("/", (GreetCustomerHandler handler) => handler.Handle(new GreetCustomer(1)));
app.Run();
