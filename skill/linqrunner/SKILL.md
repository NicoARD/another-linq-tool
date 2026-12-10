---
name: linqrunner
description: Run C# snippets against a .NET project's real built code with the `linqrunner` command, instead of creating a throwaway console project, a scratch unit test, or a temporary endpoint. Use this whenever you want to call a method or service from a .NET solution to see what it actually returns, check behaviour after a change, reproduce a bug, query the application's database through its EF Core DbContext, inspect generated SQL, resolve a service from the app's dependency injection container, or try a NuGet package or a piece of C#. Reach for it any time the next step would otherwise be "let me write a quick test program", and whenever the user asks to run, try, poke at, or verify part of a C# project, or mentions `.linq` scripts or linqrunner.
---

# linqrunner

`linqrunner` runs a C# script against a project's compiled assemblies. A script is a few lines of C# with some `@directive` lines on top saying which DLLs, services, and database to load. That makes it the quickest honest way to find out what code does: you call the real method with real inputs and read the result, without adding a project, a test, or an endpoint that someone later has to delete.

Use it to learn or confirm something. It does not replace the project's test suite: when a behaviour should stay verified, write a real test too.

## Before the first run

Check the tool is there:

```
linqrunner --version
```

If the command is not found, tell the user. It is a `dotnet tool` built from the AnotherLinqTool repository (`dotnet pack cli/LinqRunner.Cli -c Release -o artifacts`, then `dotnet tool install --global AnotherLinqTool.Cli --add-source artifacts`) and is not on NuGet.org, so you cannot install it without that repository. Ask before falling back to temporary code.

## The loop

1. **Build the project** you want to exercise (`dotnet build path/to/Project.csproj`). Scripts run against the compiled DLL, so an edit to the project's source has no effect until you build again. A stale DLL is the most common reason a script "doesn't see" a change. If the DLL is already newer than the sources, the build can be skipped.
2. **Find the output DLL**, normally `bin/Debug/<tfm>/<ProjectName>.dll` beside the csproj. Reference the project that owns the composition root or the code under test; its dependencies in the same folder (other projects, NuGet packages) are picked up automatically.
3. **Write the script and run it.** For a one-off check, pipe it in so no file is left behind. For something worth rerunning, save a `.linq` file.
4. **Read the result**, fix the script or the code, repeat.

One-off, from bash:

```bash
linqrunner - <<'EOF'
@assembly src/Shop.Api/bin/Debug/net9.0/Shop.Api.dll
@namespace Shop.Pricing

new DiscountCalculator().Apply(total: 120m, code: "SPRING10")
EOF
```

From PowerShell, use a single-quoted here-string: `@' ... '@ | linqrunner -`.

Options go after the `-`: `linqrunner - --sql <<'EOF'`.

With a piped script, relative paths in directives resolve from the current directory. In a saved file they resolve from the file's folder, so the file keeps working wherever it is run from.

The application's code runs with your shell's current directory as its own. A relative path inside its configuration (`Data Source=app.db`, a log folder) therefore lands wherever you run from: run from the folder the app normally starts in to reach its files, or from a scratch folder to stay away from them.

## Writing a script

Directives come first, one per line, before any C#. Everything after is ordinary C# script: top-level statements, `await` anywhere, local functions, and your own `record`/`class` declarations.

**The last line decides what is shown.** An expression with no trailing semicolon is the result. Sequences print as a table, objects as `Name : value` lines. End with a semicolon and nothing is shown.

```csharp
var orders = LoadOrders();
orders.Where(o => o.Total > 100).Select(o => new { o.Id, o.Total })
```

**`Dump()` shows intermediate values.** It works on anything, takes an optional label, and returns its input, so it can sit in the middle of a chain: `query.Dump("before filter").Where(...)`. `Console.WriteLine` works too. Prefer projecting to an anonymous type with the few properties you care about; dumping a whole entity graph buries the answer.

Already imported: `System`, `System.Linq`, `System.Collections.Generic`, `System.Threading.Tasks`, `System.Text`. Add others with `@namespace`.

Scripts are a separate assembly, so they see only the project's `public` types and members. To reach something `internal` or `private`, go through a public caller or use reflection.

### Directives

| Directive | Meaning |
| --- | --- |
| `@assembly <path>` | Load a DLL. Repeatable. |
| `@namespace <Namespace>` | Add a `using`. Repeatable. |
| `@package <id>[@version]` | Restore and reference a NuGet package. Repeatable. |
| `@appsettings <path>` | Load a configuration JSON file; later files override earlier ones. Repeatable. |
| `@service <Namespace.Type.Method>` | Run a service registration method. Repeatable. |
| `@context <Namespace.Type>` | The EF Core `DbContext` type to expose as `Db`. |
| `@provider <sqlite\|sqlserver>` | Database provider for `Db`. |
| `@connection <connection string>` | Connection string for `Db`. |
| `@factory <Namespace.Type.Method>` | A method that builds the `DbContext`, when its constructor is unusual. |

Every directive has a command-line option that adds to it or overrides it (`linqrunner --help` lists them). `--connection` is the useful one: it points a script at a database without putting the connection string in the file.

## Using the application's services

To exercise a service with its real dependencies, let the application wire itself up. Point `@service` at the project's registration method (the `AddInfrastructure(this IServiceCollection, IConfiguration)` kind of method, usually called from `Program.cs`) and `@appsettings` at its configuration. The script then gets `Services`, a scoped `IServiceProvider`:

```csharp
@assembly src/Shop.Api/bin/Debug/net9.0/Shop.Api.dll
@namespace Shop.Orders
@appsettings src/Shop.Api/appsettings.json
@appsettings src/Shop.Api/appsettings.Development.json
@service Shop.Infrastructure.DependencyInjection.AddInfrastructure

var service = Services.GetRequiredService<OrderService>();
await service.GetOverdueAsync(DateTime.UtcNow)
```

- The registration method may take `IServiceCollection`, `IConfiguration`, both, or neither; a `Startup`-style instance class works too. Look at how the project registers its services and name those methods. Several `@service` lines run in order.
- `Services` exists only when a `@service` or `@appsettings` directive is present; otherwise the name does not compile. With it, `Microsoft.Extensions.DependencyInjection` and `Microsoft.Extensions.Configuration` are imported for you.
- Configuration is exactly the `@appsettings` files you list, in order. Nothing is added automatically: no `appsettings.Development.json`, environment variables, or user secrets. If the app depends on a value from one of those, set it in the script's registrations or tell the user what is missing.
- If the registrations add a `DbContext`, `@context` alone exposes it as `Db`, taken from the same scope so services and the script share one instance.
- Registrations that live inline in `Program.cs` (not in a method) cannot be called. Either construct the class under test by hand in the script, or, if the user agrees, move the registrations into a method.
- The web host is not started. There is no HTTP pipeline, `HttpContext`, or hosted services; things that need them must be supplied by hand or tested another way.

## Querying the database

Without services, describe the context directly:

```csharp
@assembly src/Shop.Data/bin/Debug/net9.0/Shop.Data.dll
@namespace Shop.Data
@context Shop.Data.ShopDbContext
@provider sqlite

Db.Orders.Where(o => o.Status == OrderStatus.Open).OrderBy(o => o.CreatedAt).Take(20)
```

```
linqrunner query.linq --connection "Data Source=shop.db" --sql
```

`--sql` prints the SQL EF Core ran (on standard error, after the result), which answers "what query does this LINQ produce" and "is this an N+1" directly. To see the SQL without running the query, or without a reachable database, end the script with `query.ToQueryString()` (add `@namespace Microsoft.EntityFrameworkCore`); a placeholder `@connection` is enough for that, because no connection is opened. `--bypass-query-filters` ignores global query filters such as soft-delete or tenant filters. Sequences stop at 1000 rows; change that with `--limit`.

When `@provider` and a connection are given together with `@service`, they are applied last and replace the application's own `DbContext` registration, which is how you run the app's services against a different database.

## Reading the outcome

| Exit code | Meaning | What to do |
| --- | --- | --- |
| 0 | Ran. | The result is on standard output. |
| 1 | The script failed. | A compile error (`file(line,col): error CS…`) or an exception, on standard error. Fix the script, or you have found the bug. |
| 2 | Setup failed. | A bad option, a missing file, or an assembly, package, or service that would not load. Fix the directives. |

Add `-v` for a stack trace. Add `--json` when you need the result as structured data instead of a table.

Typical setup problems:

- **A type or namespace is not found**: the DLL is stale (rebuild), the wrong project's DLL is referenced, or the type is not public.
- **`Services` or `Db` does not exist**: the directive that creates it is missing.
- **A service cannot be resolved**: a registration method was left out. Add the `@service` line that registers the missing dependency.

## Care with real systems

A script runs the application's actual code with the user's permissions against whatever the configuration points at. Treat it like running the app.

- Default to reading. Do not call anything that writes to a database, sends email, charges a card, or calls an external API unless the user asked for that. If the code under test has side effects, say so and confirm first. Read the body of a method before calling it: a harmless-looking query method can still call `EnsureCreated`, `Migrate`, or `SaveChanges`.
- Check which database and environment the configuration targets before running, and prefer a development or local one. If the only connection available looks like production, stop and ask.
- Do not write connection strings or other secrets into a script file or into the conversation. Load them through an `@appsettings` file that already holds them, or pass `--connection` from an environment variable.

## Keeping scripts

Most checks are one-offs: pipe them in and leave nothing behind. When a script is worth rerunning (a diagnostic query, a reproduction for a bug report), save it as a `.linq` file where the user wants it, with paths relative to the file. The same file opens and runs in the Another LINQ Tool VS Code extension. Do not leave scratch files in the repository unasked.
