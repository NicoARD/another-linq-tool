// This script defines its own profile, so it needs no saved profile. Paths are relative to this file.
// Build the fixture first: dotnet build ../fixtures/TestModel
@assembly ../fixtures/TestModel/bin/Debug/net9.0/TestModel.dll
@namespace TestModel
@appsettings ../fixtures/TestModel/appsettings.json
@service TestModel.ServiceRegistration.AddTestModel
@context TestModel.TestDbContext
@provider sqlite
@connection Data Source=linqrunner-demo.sqlite

Db.Database.EnsureCreated();

// The application's own service, sharing the same DbContext as Db.
var customers = Services.GetRequiredService<CustomerService>();
customers.ActiveNames().Dump("Active customers");

Db.Products.OrderBy(product => product.Name)
