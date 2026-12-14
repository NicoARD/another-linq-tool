# linqrunner

Run C# against your own application without writing a throwaway program. A short script can call a handler with its real dependencies, query the database through your EF Core model, seed test data, or just compute something, and it shows the result as a value, an object, or a table.

```csharp
@project ../src/MyApp
@host
@namespace MyApp.Orders

Services.GetRequiredService<PlaceOrderHandler>().Handle(new PlaceOrder(42))
```

`@project` builds the application before each run, and `@host` gives the script the services and configuration from the application's own `Program.cs`, without starting it.

## The toolset

linqrunner is one engine and three ways to use it. A script behaves the same in all of them.

| Tool | Folder | Use it for |
| --- | --- | --- |
| **`linqrunner`** command-line tool | [cli/](cli/README.md) | Running a script from a terminal or a build pipeline. Output as text, Markdown, CSV, or JSON. |
| **Another LINQ Tool** VS Code extension | [extension/](extension/README.md) | Running and debugging scripts in the editor, with IntelliSense, a result panel, script collections, and stateful notebooks. |
| **Claude skill** | [skill/](skill/README.md) | Letting Claude use `linqrunner` to try out parts of a .NET project instead of writing temporary test programs. |
| **Engine** | [runner/](runner/README.md) | What the tools above run on: Roslyn compilation, assembly and NuGet loading, services and `DbContext` construction, SQL capture, and result serialization. |

The command-line tool hosts the engine in-process. The extension starts it as a separate process and talks to it over JSON-RPC.

## Install

Each tool installs with one command, and none of them needs a copy of this repository.

| Tool | Command | Needs |
| --- | --- | --- |
| `linqrunner` command-line tool | `dotnet tool install --global linqrunner` | .NET SDK 8 or newer |
| VS Code extension | `code --install-extension N-Tsoulos.another-linq-tool` | VS Code |
| Claude skill | `claude plugin install linqrunner --marketplace NicoARD/another-linq-tool` | Claude Code 2.1.275 or newer |

The Claude skill installs the command-line tool itself the first time it needs it. The packages are [linqrunner on NuGet.org](https://www.nuget.org/packages/linqrunner) and [Another LINQ Tool on the Marketplace](https://marketplace.visualstudio.com/items?itemName=N-Tsoulos.another-linq-tool).

## Quick start

**In a terminal**, with a script such as [examples/hello.linq](examples/hello.linq):

```powershell
linqrunner hello.linq
```

```text
Name   Age
-----  ---
Ada    36
Grace  45
(2 rows)
```

The [command-line guide](cli/README.md) covers every option, running from source, and exit codes. `linqrunner --help` lists the options, and `linqrunner --describe` lists the tables, services, and types a script can use.

**In VS Code:** create a `.linq` file, and press <kbd>Shift</kbd>+<kbd>Enter</kbd>. Its [user guide](extension/README.md) covers saved profiles, collections, notebooks, and settings.

**With Claude:** in a .NET repository, ask it to run, check, or query something ("what does this handler return for order 42?"). It picks the skill up on its own; [skill/README.md](skill/README.md) describes what it does with it.

## Scripts

A script carries its own settings as directives at the top, so the same file runs in every tool with no options:

```csharp
@assembly ../MyApp/bin/Debug/net10.0/MyApp.dll
@namespace MyApp.Domain
@context MyApp.Data.AppDbContext
@provider sqlite
@connection Data Source=app.db

Db.Customers.Where(c => c.IsActive)
```

Settings shared by many scripts go in a profile file: put the directives once in `.linqrunner/default.linq` at the root of your repository and every script below it uses them. The [command-line guide](cli/README.md#profile-files) describes profile files and every directive.

Ordinary C# scripts and LINQPad-style Expression, Statements, and Program queries all run. Final expressions and `Dump()` calls are displayed; nested objects and collections are kept.

## Another LINQ Tool (VS Code extension)

The extension is the editor front end of linqrunner. It adds:

| Workflow | File Types | Best For |
| --- | --- | --- |
| Single script | `.linq`, `.csx` | A quick query, experiment, or reusable script |
| Script collection | `.linqc`, `.csxc` | Independent queries with shared setup and saved results |
| Stateful notebook | `.linqnb`, `.csxnb` | Ordered C# and Markdown cells with shared live variables |

Press <kbd>Shift</kbd>+<kbd>Enter</kbd> to run and <kbd>F5</kbd> to debug with breakpoints. IntelliSense uses the script's settings, including referenced projects, packages, and the typed `DbContext`. Saved profiles keep connection strings in VS Code Secret Storage.

The packaged extension includes the engine and reuses a compatible installed .NET runtime or acquires one through Microsoft's .NET Install Tool, so its users do not need to install .NET by hand.

Setup, collections, notebooks, profiles, commands, and settings are in the [extension guide](extension/README.md).

## Build From Source

You need:

- .NET 8 SDK or newer
- Node.js 20 or newer
- Visual Studio Code 1.85 or newer (extension only)

Build the engine, the command-line tool, and the test fixtures together from the repository root:

```powershell
dotnet build AnotherLinqTool.sln
```

Build a release-candidate VSIX of the extension:

```powershell
cd extension
npm install
npm test
npm run release:check
```

On Windows, run `build.bat` from the repository root to publish the portable runner and compile the extension without creating a VSIX. Run `release-vsix.bat` to build, create the versioned VSIX in the `extension` directory, and verify its runner payload. Install the extension dependencies first with `npm install` in the `extension` directory.

`release:check` publishes the .NET runner into the extension, compiles TypeScript, and creates a `.vsix` package. Install that VSIX in a clean VS Code profile to validate the release artifact. For local development, open the `extension` folder in VS Code and press <kbd>F5</kbd>. In the Extension Development Host window, open a script in `../examples`, then press <kbd>Shift</kbd>+<kbd>Enter</kbd> or run **Another LINQ Tool: Run Current File**.

The complete extension setup, usage, profiles, and settings guide is in [extension/README.md](extension/README.md).

## Development And Validation

Extension and runner checks run from the `extension` directory:

| Command | Checks |
| --- | --- |
| `npm run compile` | TypeScript compilation |
| `npm test` | Compilation and collection/notebook XML round-trip tests |
| `npm run test:stateful` | Runner build and shared-state, restart, completion, cancellation-isolation, and `@project`/`@host` tests |
| `npm run build:runner` | Publishes the bundled portable .NET runner |
| `npm run test:integration` | Native VS Code notebook and debugger integration |
| `npm run release:check` | Runner publish, extension compilation, VSIX packaging, and payload validation |

Build the runner before running integration tests. The test launcher uses an isolated VS Code profile and the locally installed Microsoft C# and .NET Install Tool extensions. It downloads a test copy of VS Code unless `VSCODE_EXECUTABLE` points to an installed executable:

```powershell
npm run build:runner
$env:VSCODE_EXECUTABLE = "$env:LOCALAPPDATA\Programs\Microsoft VS Code\Code.exe"
npm run test:integration
```

Integration checks cover untitled collection creation, both collection extensions, namespace and code completion, independent execution, saved/cleared outputs, XML/UI switching, setup-cell ordering, ordinary-script execution, and notebook breakpoints with stepping and local inspection.

The command-line tool has its own smoke tests, run from the repository root after building it and the fixture:

```powershell
dotnet build cli/LinqRunner.Cli
dotnet build fixtures/TestModel
node --test cli/test/cli.test.js
```

CI runs `npm test`, `npm run test:stateful`, the command-line tests, and `npm run release:check` on Windows. The interactive integration suite is a separate local check and requires a desktop environment.

## Repository layout

```text
runner/LinqRunner/     The engine: Roslyn execution, loading, services, DbContext, JSON-RPC server
cli/LinqRunner.Cli/    linqrunner command-line tool, hosting the engine in-process
cli/test/              Command-line smoke tests
skill/                 Claude plugin with the skill that drives the command-line tool
extension/             VS Code extension: editor integration, notebooks, profiles, and results
extension/scripts/     Build, format tests, native integration tests, and package checks
fixtures/TestModel/    Example model assembly used by the samples and tests
fixtures/TestApp/      Small web application used by the tests of @project and @host
examples/              Sample C# query scripts
AnotherLinqTool.sln    Runner, command-line tool, and fixture
```

The runner owns Roslyn compilation, dependency loading, service and DbContext construction, SQL capture, and bounded result serialization. The extension owns saved profiles, runtime selection, notebook persistence, source mapping, and presentation. The command-line tool owns argument parsing and text output. Application assemblies are reused within a runner process; dependency changes trigger process replacement rather than in-process unloading.

Profile directives in a script (`@assembly`, `@service`, …) are parsed in two places that must stay in step: `runner/LinqRunner/Scripting/ScriptDirectives.cs` for the command-line tool, and `extension/src/inlineProfile.ts` for the extension, which needs them before it can choose a runtime and start a runner. Building a `@project` is likewise done twice, in `cli/LinqRunner.Cli/ProjectResolver.cs` and `extension/src/projectResolver.ts`.

## Samples

- `examples/hello.linq` — basic LINQ query
- `examples/dump.linq` — inline `Dump()` output
- `examples/linqpad-expression.linq` — LINQPad Expression query header
- `examples/linqpad-statements.linq` — LINQPad Statements query with a final value
- `examples/linqpad-program.linq` — LINQPad Program query with async `Main`
- `examples/program-directives.linq` — `@kind` and `@namespace` Program query
- `examples/using-dll.linq` — types from an external assembly
- `examples/db-query.linq` — EF Core profile and SQLite database
- `examples/inline-profile.linq` — a script that defines its own profile, services, and database

To use the assembly or database samples, first build the fixture:

```powershell
dotnet build fixtures/TestModel
```

`examples/inline-profile.linq` then runs as is, in VS Code or with `linqrunner`. For the other database samples, create the equivalent profile through **Another LINQ Tool: Configure Profiles**. `linqrunner.json` remains only as a legacy import format; its profiles are migrated to VS Code user settings on first activation.

## Security

Scripts are arbitrary C# code and run with your user permissions; the runner is not a sandbox. Only run scripts and load assemblies or packages you trust. This applies equally to the command-line tool: a script's directives can load any assembly or package it names. Connection strings entered through the profile editor are stored in VS Code Secret Storage, not in the settings JSON.

A `@connection` directive stores the connection string in the script as plain text; keep real credentials in a saved profile, or pass `--connection` from a secret in your pipeline.

Collections persist result values, console output, SQL, and parameters. Use **Clear All Results**, then save, before sharing files that may contain sensitive data. Profile exports can also contain connection strings.

Runtime acquisition does not install an SDK. Profiles that restore NuGet packages need a .NET SDK capable of targeting the selected execution runtime.

## License

This project is licensed under the [PolyForm Internal Use License 1.0.0](LICENSE).
