using Microsoft.EntityFrameworkCore;
using TestApp;
using TestModel;

// A small web application whose services are registered inline, the way most minimal-API apps are.
// It exercises @host: scripts get this container without the application offering a registration method.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<TestDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddScoped<CustomerService>();
builder.Services.AddScoped<GreetCustomerHandler>();

var app = builder.Build();

// Nothing from here on may run under @host: the host is taken as soon as it is built.
StartupMarker.RanPastBuild = true;

app.MapGet("/", (GreetCustomerHandler handler) => handler.Handle(new GreetCustomer(1)));
app.Run();
