# linqrunner

`linqrunner` runs a few lines of C# from a terminal, with no project around them. Point it at your own .NET application and those lines can call its handlers and services with their real dependencies, query the database through its EF Core model, and show what comes back as a value, an object, or a table.

It replaces the throwaway console app, scratch test, or temporary endpoint you would otherwise write to answer "what does this return?" or "what is in that table?".

```csharp
@project ../src/MyApp
@host

Services.GetRequiredService<PlaceOrderHandler>().Handle(new PlaceOrder(42))
```

- **Runs your application's real code.** `@project` builds the application and `@host` gives the script the services and configuration from its own `Program.cs`, without starting it.
- **Queries the database through your model.** `Db` is your EF Core `DbContext`; `--sql` shows the SQL each query ran, and `--rollback` undoes whatever the script wrote.
- **Shows you what is there.** `--describe` lists the tables, services, and types a script can use, so you do not have to look names up in the source.
- **Fits a terminal or a pipeline.** Output as text, Markdown, CSV, or JSON, script from a file or standard input, and exit codes that tell success from a failed script. Repeat runs take a fraction of a second.

The same scripts run in VS Code with the [Another LINQ Tool extension](https://github.com/NicoARD/another-linq-tool/blob/master/extension/README.md), and [Claude can write and run them](https://github.com/NicoARD/another-linq-tool/blob/master/skill/README.md) while it works on your code. All three use one engine, so a script gives the same result in each.

```text
> linqrunner examples/hello.linq
Name   Age
-----  ---
Ada    36
Grace  45
(2 rows)
```

## Install

You need the .NET 8 SDK or newer. Install it as a `dotnet tool` from [NuGet.org](https://www.nuget.org/packages/linqrunner) so `linqrunner` is on your PATH:

```powershell
dotnet tool install --global linqrunner
```

and update it later with:

```powershell
linqrunner server stop
dotnet tool update --global linqrunner
```

Run `linqrunner server stop` before updating or uninstalling: a background process left by an earlier run (see "Repeat runs") keeps the tool's files in use.

To work from a clone of the [repository](https://github.com/NicoARD/another-linq-tool) instead, run it straight from source:

```powershell
dotnet run --project cli/LinqRunner.Cli -- examples/hello.linq
```

or install your own build:

```powershell
dotnet pack cli/LinqRunner.Cli -c Release -o artifacts
dotnet tool install --global linqrunner --add-source artifacts
```

## Usage

```text
linqrunner <script> [options]
linqrunner - [options]            Read the script from standard input.
```

| Option | Meaning |
| --- | --- |
| `--profile <name>` | Use the settings in `.linqrunner/<name>.linq`. Without it, `.linqrunner/default.linq` is used when it exists. |
| `--no-profile` | Ignore profile files. |
| `-q`, `--quiet` | Do not print notes and warnings, only results and errors. |
| `--project <path>` | Build a project (file or folder) and reference its output. `dotnet build` arguments may follow the path in the same value. Repeatable. |
| `--no-build` | Do not build projects; use their existing output. |
| `--no-server` | Run in this process instead of the background process that keeps things loaded between runs. |
| `-a`, `--assembly <path>` | Reference a DLL. Repeatable. |
| `-i`, `--import <namespace>` | Import a namespace. Repeatable. |
| `-p`, `--package <id[@version]>` | Restore and reference a NuGet package. Repeatable. |
| `--host` | Use the services of the application's own startup (its `Program.cs`), without starting it. |
| `--environment <name>` | Hosting environment for `--host` (default `Development`). |
| `--logs` | With `--host`, keep the application's own logging, so its log lines are printed. |
| `--appsettings <path>` | Load a configuration JSON file; later files override earlier ones. Repeatable. |
| `--service <Type.Method>` | Run a service registration method (`Namespace.Type.Method`). Repeatable. |
| `--context <type>` | `DbContext` type exposed to the script as `Db`. |
| `--provider <name>` | Database provider: `sqlite` or `sqlserver`. |
| `--connection <string>` | Connection string for the provider. |
| `--factory <Type.Method>` | Custom `DbContext` factory method. |
| `--ef-version <version>` | EF Core version, when the provider must be restored. |
| `--bypass-query-filters` | Ignore EF Core global query filters for reads. Works for a context built from `--provider` and for one the application registers with `AddDbContext`; not with `--factory`. |
| `--check` | Load everything and compile the script, but do not run it. |
| `--describe` | List what a script can use: `Db` and its sets, registered services, and public types. Needs no script. |
| `--describe-type <name>` | Show the public members of the types matching a name, or the types in a namespace. Repeatable. Needs no script. |
| `--rollback` | Run inside a transaction on `Db` and roll it back at the end, so database changes are not kept. |
| `--limit <rows>` | Maximum rows shown for a sequence (default 1000). |
| `--sql` | Also print the SQL that EF Core ran (to standard error). |
| `--format <name>` | Output format: `text` (default), `markdown`, `csv`, or `json`. The `LINQRUNNER_FORMAT` environment variable sets the default. |
| `--json` | Same as `--format json`. |
| `-v`, `--verbose` | Print stack traces and timing. |
| `-h`, `--help` | Show help. |
| `--version` | Show the version. |

Options can appear before or after the script, and `--name=value` works as well as `--name value`. Unknown options, missing values, and a second script are errors.

## Scripts that describe themselves

A script can carry its settings as directives at the top, so it needs no options and runs the same for anyone, here and in VS Code:

```csharp
@project ../MyApp
@namespace MyApp.Domain
@appsettings ../MyApp/appsettings.json
@service MyApp.DependencyInjection.AddInfrastructure
@context MyApp.Data.AppDbContext
@provider sqlite
@connection Data Source=app.db

Db.Customers.Where(c => c.IsActive)
```

The directives are `@project`, `@host`, `@environment`, `@assembly`, `@package`, `@namespace`, `@appsettings`, `@service`, `@context`, `@provider`, `@connection`, `@factory`, and `@efcore`. They are described in the [extension guide](https://github.com/NicoARD/another-linq-tool/blob/master/extension/README.md).

- `@project <file or folder> [dotnet build arguments]` builds the project before the script runs and references whatever it produces, so a script never runs against a stale build or a guessed `bin/Debug/...` path. Arguments such as `-c Release` or `-f net9.0` choose which output; for a multi-targeted project with no `-f`, the newest framework this runtime can load is used. The first build after a while takes several seconds while the build server starts; later ones add well under a second. If the application is running at the time and holds its build output, the project is built to `obj/linqrunner/` in its folder instead, so neither gets in the other's way.
- `@host` gives the script the application's real services, as its `Program.cs` builds them: every registration, including ones written inline, and the application's full configuration (appsettings for the environment, environment variables, user secrets). The entry point is run only until the host has been built; the web server, hosted services, and any code after `Build()` do not run. This is the same mechanism `dotnet ef` uses.
  - The environment is `Development` unless `@environment`, `--environment`, or `ASPNETCORE_ENVIRONMENT`/`DOTNET_ENVIRONMENT` says otherwise. Settings in `launchSettings.json` are not applied.
  - The application runs from its content root, as with `dotnet run`: the project's folder with `@project`, or the assembly's folder with `@assembly`. Settings are read from there, and relative paths in them (a SQLite file, a log folder) resolve there, not in your shell's folder.
  - `@service` and `@appsettings` add to the application's own; `@provider`/`@connection`/`@factory` still replace its `DbContext` registration.
  - The application's log output is discarded unless `--logs` is given.
  - An application that does not build a host, or fails before it does, is reported; fall back to `@service`.
  - `@host` and `@environment` are not available in the VS Code extension yet.
- Relative paths in directives resolve from the script's folder. Relative paths in options resolve from the current directory.
- Options add to the repeatable directives and override the single-value ones, so `--connection` can point a script at another database without editing it.
- `@profile <name>` selects a [profile file](#profile-files). Profiles saved in the VS Code extension, and their stored connection strings, are not available here; a name with no file is ignored with a warning.
- `@framework` cannot change the runtime of a process that is already running, so a mismatch is a warning. The tool runs on the newest installed .NET runtime.

## Profile files

Settings shared by a project's scripts go in a profile file, so no script has to repeat them. A profile is a file of directives in a `.linqrunner` folder, normally at the repository root:

```csharp
// .linqrunner/default.linq
@project src/Shop.Api
@host
@namespace Shop.Orders
@context Shop.Data.ShopDbContext
```

- `.linqrunner/default.linq` applies to every script in that folder or below it, including one piped in from there. `@profile staging` in a script, or `--profile staging`, uses `.linqrunner/staging.linq` instead.
- Paths in a profile are relative to the folder that contains `.linqrunner`.
- Code below the directives runs before every script that uses the profile, so variables and helper functions declared there are available to each script. Use it for what every script would otherwise repeat, such as acting as a test user. Keep it quick and free of side effects: it also runs for a one-line query.
- The script's own directives are layered on top: repeatable ones add to the profile's, single-value ones replace them. Options are layered on top of both.
- `--no-profile` ignores profile files. `-v` prints which profile was used.
- These are separate from the profiles saved in the VS Code extension, which the command-line tool cannot read.

## Looking before running

`--describe` answers "what can a script use here?" from the same settings a script would run with, given as options or taken from a script's directives (the script itself is not run):

```text
> linqrunner --describe --project src/Shop.Api --host --context Shop.Data.ShopDbContext
Globals
  Db        Shop.Data.ShopDbContext
  Services  IServiceProvider (scoped)

Db sets (ShopDbContext)
  Db.Orders  (Order)  Id: int, Total: decimal, Status: OrderStatus
...
```

`--describe-type OrderService` prints a type's constructors, properties, and methods, and `--describe-type Shop.Orders` lists the types in that namespace. In a large solution `--describe` names the namespaces and sets without detailing them, so it stays short enough to read. `--check` goes one step further for a finished script: it loads the assemblies, builds the services and the context, and compiles the script, then stops, so mistakes show up without any of the script's code running.

## Trying code that writes

`--rollback` opens a transaction on `Db` before the script runs and rolls it back when it ends, whether it succeeded or failed. The script, and any application service that shares the context, can insert, update, and delete, read the outcome back, and leave the database as it was.

It covers that one context's connection. Work done through another `DbContext`, another connection, or outside the database (files, messages, HTTP calls) is not undone, and code that starts its own transaction on the same context will fail because one is already open. Leave the option off to keep the changes, for example when a script exists to add test data.

## Repeat runs

Most of a run's time goes into starting the C# compiler and loading your application's assemblies, and neither changes from one run to the next. So the first run leaves a background process behind with both loaded, and later runs hand their script to it. On the sample application in this repository, a script that took 1.6 seconds takes 0.3 this way. The build check of `--project` is not part of that and still takes its time on every run; `--no-build` skips it.

Nothing needs to be started or stopped by hand:

- There is one background process per set of referenced assemblies and packages. It ends by itself after 10 minutes without work, after 200 runs, or when it grows past 1.5 GB. At most four are kept; starting a fifth ends the one unused for longest.
- When a build changes one of its assemblies, it ends and the run starts a new one, so a script never runs old code.
- The application's services and its `DbContext` are built anew for every script, exactly as without the background process, and each run gets its caller's environment variables and current folder. Edits to settings files therefore apply to the next run.
- If the background process is busy with another script, cannot be started, or does not answer, the script runs in the foreground as before.
- It loads assemblies from memory and does not keep your build output open, so builds are not blocked. A native library an assembly loads (SQLite's, for example) does stay in use until the process ends.

What does carry over between scripts is static state: a static field your code sets in one script still has that value in the next, until the background process ends. If a result depends on that, run with `--no-server`.

`linqrunner server status` lists the background processes with their memory use, and `linqrunner server stop` ends them. `--no-server`, or `LINQRUNNER_NO_SERVER=1` in the environment, turns the whole mechanism off. `--logs` always runs in the foreground, because the application's log lines go to the terminal. A script that reads from standard input, or that ends the process itself (`Environment.Exit`), also needs `--no-server`.

The pipe the two processes talk over is open to your user account only.

## Output

By default the script's console output is printed first, then each `Dump()` call (with its label), then the value of the final expression. Sequences print as tables, objects as `Name : value` lines, and everything else as text. All of that goes to standard output.

Warnings, compile errors (as `file(line,column): error CS…`), exceptions, and `--sql` output go to standard error, so piping standard output gives you only the data.

When a sequence comes back empty, a `note:` line on standard error says what may be behind it: that a global query filter applies to the entity queried (and that `--bypass-query-filters` runs the query without it), that the rows are missing even with filters bypassed, or that the sequence was a `List<object>` and so has no columns to show. These notes are printed under `-q` too.

`--format markdown` prints sequences and objects as Markdown tables, `Dump()` labels in bold, and console output in a code block, ready to paste into a chat, an issue, or a document. `--format csv` prints sequences as CSV with no row count, for a spreadsheet or another program; console output moves to standard error so the CSV stays clean.

`--json` replaces the text with the complete result object the extension receives: value, dumps, diagnostics, error, console output, and SQL. Use it when another program consumes the result.

Console output is captured and printed when the script finishes; it is not streamed while the script runs.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | The script ran successfully. |
| 1 | The script failed: a compile error or an unhandled exception. |
| 2 | Bad usage or setup: an unknown option, a missing file, an assembly, package, or service that could not be loaded. |
| 130 | Cancelled with Ctrl+C. |

The first Ctrl+C asks the script to stop. A script stuck in synchronous code cannot respond to that, so the process ends two seconds later; a second Ctrl+C ends it immediately.

## Security

Scripts are arbitrary C# and run with your permissions. A script's directives can load any assembly or package it names, so only run scripts you trust. A `@connection` directive stores the connection string in the file as plain text; in a pipeline, pass `--connection` from a secret instead.

## Tests

```powershell
dotnet build cli/LinqRunner.Cli
dotnet build fixtures/TestModel
node --test cli/test/cli.test.js
```
