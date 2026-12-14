# Another LINQ Tool

Run and debug C# queries against your own code, packages, services, and EF Core models without creating a console application. Write a query, run it, and see values, objects, and tables, from VS Code or from a terminal.

This repository holds an execution engine and three ways to use it:

| Part | Folder | What it is |
| --- | --- | --- |
| **VS Code extension** | [extension/](extension/README.md) | Editor integration: run and debug scripts, collections and notebooks, profiles, IntelliSense, and a result panel. |
| **Command-line tool** | [cli/](cli/README.md) | `linqrunner`: runs a script from a terminal or a build pipeline and prints the result as text, Markdown, CSV, or JSON. |
| **Claude skill** | [skill/](skill/README.md) | Teaches Claude to use `linqrunner` to try out parts of a .NET project, instead of writing temporary test programs. |
| **Runner** | [runner/](runner/README.md) | The engine: Roslyn compilation, assembly and NuGet loading, services and `DbContext` construction, SQL capture, and result serialization. |

The extension drives the runner as a separate process over JSON-RPC. The command-line tool hosts the same engine in-process. A script behaves the same in both.

## Quick start

**In VS Code:** [install the extension from the Marketplace](https://marketplace.visualstudio.com/items?itemName=N-Tsoulos.another-linq-tool), create a `.linq` file, and press <kbd>Shift</kbd>+<kbd>Enter</kbd>. The [user guide](extension/README.md) covers profiles, collections, notebooks, and settings.

**In a terminal:**

```powershell
dotnet build cli/LinqRunner.Cli
dotnet run --project cli/LinqRunner.Cli -- examples/hello.linq
```

```text
Name   Age
-----  ---
Ada    36
Grace  45
(2 rows)
```

See the [command-line guide](cli/README.md) for options, installing it as a `dotnet tool`, and exit codes.

A script can carry its own settings as directives, so the same file runs in both places with no profile and no options:

```csharp
@assembly ../MyApp/bin/Debug/net10.0/MyApp.dll
@namespace MyApp.Domain
@context MyApp.Data.AppDbContext
@provider sqlite
@connection Data Source=app.db

Db.Customers.Where(c => c.IsActive)
```

To work against an application as it really runs, point at its project. `@project` builds it before each run, and `@host` gives the script the services and configuration from the application's own `Program.cs`, without starting it:

```csharp
@project ../src/MyApp
@host
@namespace MyApp.Orders

Services.GetRequiredService<PlaceOrderHandler>().Handle(new PlaceOrder(42))
```

Put those directives once in `.linqrunner/default.linq` at the repository root and every script below it uses them, in VS Code and in the terminal. The [command-line guide](cli/README.md#profile-files) describes profile files, and `linqrunner --describe` lists the tables, services, and types a script can use.

## VS Code extension

| Workflow | File Types | Best For |
| --- | --- | --- |
| Single script | `.linq`, `.csx` | A quick query, experiment, or reusable script |
| Script collection | `.linqc`, `.csxc` | Independent queries with shared setup and saved results |
| Stateful notebook | `.linqnb`, `.csxnb` | Ordered C# and Markdown cells with shared live variables |

Press <kbd>Shift</kbd>+<kbd>Enter</kbd> to run a script or the focused collection block. Set breakpoints and press <kbd>F5</kbd> to debug. Final expressions and `Dump()` calls render as inspectable values, objects, and tables.

The packaged extension includes one portable roll-forward runner. It reuses a compatible installed runtime or acquires one through Microsoft's .NET Install Tool, so extension users do not need to install .NET manually or wait for a runner rebuild when a newer runtime is selected.

It supports ordinary C# scripts, LINQPad-style Expression, Statements, and Program queries, external assemblies and imports, NuGet packages, and opt-in EF Core `DbContext` profiles.

Create a `.linq` script or `.linqc` collection from VS Code's **New File** picker, the Command Palette, or Explorer context menu. Both open untitled, so you can start editing without saving first. The Explorer command uses the selected folder and avoids existing filenames.

Editor IntelliSense uses the active script profile, including its prelude, imports, referenced DLLs, NuGet packages, and typed `DbContext`. Profile and namespace metadata can also be completed in native directives and LINQPad query headers.

LINQPad `Expression` and `Statements` query kinds are interchangeable in Another LINQ Tool. Both are executed dynamically: statements run normally, and a final expression without a semicolon is automatically displayed.

Result values and `Dump()` output retain nested objects and collections. Expand their disclosure arrows in the result panel to navigate into lists and properties.

### Script Collections

Collections are native VS Code notebooks backed by XML, with three parts:

1. **Namespaces:** an editable directive block with profile-aware completion, initially containing `@namespace System.Text`.
2. **Shared prelude:** variables and setup rerun before each script block.
3. **Script blocks:** independently executable C# snippets with Run, Debug, Clear Results, and Collapse/Expand controls.

Select the profile in the notebook toolbar. Every block runs with that profile, the collection namespaces, and both preludes, using a fresh script submission and optional DbContext. Sibling blocks do not share variables or execution state.

Results appear beneath each block by default, including nested values, console output, diagnostics, and SQL. The toolbar can redirect presentation to the existing results panel. Latest results persist inside the XML on save; clear them before sharing sensitive data. Use **XML** / **Collection UI** to switch editors, with Save/Cancel protection for pending edits.

See the [collection walkthrough](extension/README.md#script-collections) for an example.

### Stateful Notebooks

Available starting in **1.5.1**. Independent script collections were introduced in **1.5.0**.

Choose **.linqnb - Stateful C# Notebook** from New File, Explorer, or the Command Palette. Save as
`.linqnb` or `.csxnb`; both use a separate XML-backed notebook format with
ordinary code and Markdown cells. New notebooks start with an editable
`@namespace System.Text` block with IntelliSense; run it before dependent
cells, or use Run All. There is no prelude, and the namespace block follows
normal stateful execution rather than rerunning before every cell.

Run code cells individually or use **Run All Cells** to execute from top to
bottom, skipping Markdown and stopping at the first failure. Variables,
functions, `using` statements, and a configured `Db` persist within that
notebook's runner process. Each notebook has its own process, isolated from
other notebooks, scripts, and independent collections.

**Restart Kernel** clears live state without clearing saved outputs.
**Restart and Run All** rebuilds state from the document. Changing profiles
requires a restart. Profile imports, packages, and database options apply;
profile prelude code is not automatically executed in stateful notebooks.
Put setup code in an ordinary cell instead.

Code, Markdown, latest results, and execution order save in XML. Reopening
a closed notebook starts a fresh kernel; saved output never restores live
variables or database connections. Editing an executed cell does not undo
its earlier effects. Compilation failures preserve previous state; runtime
failures may leave mutations behind. Cancellation resets the affected kernel.

Shift+Enter runs the focused code cell and F5 debugs it. Completion uses
executed submissions, not unexecuted cells earlier in the document. The
debugger supports cell breakpoints and stepping; simple watch expressions
for variables from earlier submissions are bridged to Roslyn session state.

## Build From Source

You need:

- .NET 8 SDK or newer
- Node.js 20 or newer
- Visual Studio Code 1.85 or newer (extension only)

Build the runner, the command-line tool, and the test fixture together from the repository root:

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
skill/linqrunner/      Claude skill that drives the command-line tool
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
