# Changelog

All notable changes to Another LINQ Tool are documented in this file.

## Unreleased

- Add application services to profiles (**Advanced** tab): list `appsettings` JSON files and service registration methods (`Namespace.Type.Method`), and scripts get a `Services` global backed by your application's own `IServiceCollection` and `IConfiguration`.
- With services configured, `Db` is resolved from the same scope as your application's services, so both share one `DbContext`. A provider or context factory on the profile is registered last and replaces the application's own `DbContext` registration; leave the provider on **None / custom** to use the application's registration as is.
- Let a script build its own profile with header directives instead of selecting a saved one: `@assembly`, `@package`, `@context`, `@provider`, `@connection`, `@factory`, `@appsettings`, `@service`, `@framework`, and `@efcore`. Relative paths resolve from the script's folder. Combined with `@profile`, the directives extend that saved profile.
- Add `linqrunner`, a command-line tool in `cli/` that runs a script from a terminal with the same engine: readable tables and objects by default, `--json` for tooling, `--sql`, script from standard input, strict option parsing with `--help`, Ctrl+C cancellation, and exit codes for success, script failure, and bad usage. It reads a script's own profile directives, and options add to or override them. It can be installed as a `dotnet tool`.
- Add profile files: `.linqrunner/default.linq` supplies directives to every script beneath it, and `@profile <name>` (or `--profile <name>` in `linqrunner`) selects `.linqrunner/<name>.linq`.
- `@project`, `@host`, `@environment`, and profile files work the same in the extension and in `linqrunner`: running or debugging a script in VS Code builds its projects first, and completion uses their last build.
- Add `--format markdown|csv|json|text` to `linqrunner` (default from `LINQRUNNER_FORMAT`): Markdown tables for pasting into a chat or document, CSV for spreadsheets.
- Add `--rollback` to `linqrunner`: the script runs inside a transaction on `Db` that is rolled back at the end, so code that writes can be tried without keeping its changes.
- Add `--describe` and `--describe-type <name>` to `linqrunner`, which list the `Db` sets, registered services, public types, and a type's members available to a script, and `--check`, which loads the settings and compiles a script without running it.
- Add `@host`: scripts get the services and configuration of the application's own startup (`Program.cs`), including inline registrations, without the application starting. `@environment` chooses the hosting environment (default Development).
- For an application on a shared framework such as ASP.NET Core, load the installed framework version the application targets when the runner is on a newer .NET, so it agrees with the `Microsoft.Extensions.*` assemblies beside the application.
- Under `@host`, keep the application's log output out of a script's result when it logs through Serilog or another library that replaces the logging factory, including Serilog's static `Log` class and what the application prints while it starts. Startup output is shown when startup fails.
- `@project` no longer fails when the application is running and holds its build output (`MSB3026 ... file is locked`): the project is then built to `obj/linqrunner/` in its folder and a note says so. The running application is not touched.
- `--describe` stays short in a large solution: past 150 public types it lists namespaces with counts, and past 30 `Db` sets it leaves out their columns. `--describe-type <Namespace>` lists the types in a namespace.
- `--describe` folds a family of six or more registrations of one library generic type (message handlers, validators, Swagger example providers) into a single line, and `--describe-type <that type>` lists them.
- `linqrunner --version` shows the commit the tool was built from.
- A compile error for a name that does not exist now ends with what corrects it: for a type, the namespace it is in and the `@namespace` line to add; for a member, the members the type does have.
- Code below the directives in a profile file now runs before every script that uses the profile: the place for what each script in a repository would otherwise repeat, such as acting as a test user. Compile errors keep the script's own line numbers.
- Add `-q`/`--quiet` to `linqrunner`: notes and warnings are left out, so only results and errors are printed. The note about building to `obj/linqrunner/` is now printed the first time only.
- `linqrunner` remembers where a project's output goes (in `obj/linqrunner.cache.json`) until the project file changes, which saves about half a second on every run.
- `linqrunner` keeps a background process with the compiler and the referenced assemblies loaded, so repeat runs skip most of the start-up: on the sample application a run went from 1.6 seconds to 0.3. It ends by itself after 10 minutes without work or when a build changes its assemblies, and services are still built anew for every script. `linqrunner server status` and `linqrunner server stop` show and end these processes; `--no-server` or `LINQRUNNER_NO_SERVER=1` turns them off.
- An empty sequence now comes with a `note:` when a global query filter applies to the entity queried, when it is empty even with filters bypassed, or when it was a `List<object>` and has no columns to show. `-v` names the profile file in use, or says `profile none`.
- Fix SQL going unrecorded (`--sql`, the extension's SQL view) for a context whose options differ from the first one the runner process saw.
- Fix `--bypass-query-filters` having no effect, or staying in effect, for a query the same runner process had already run the other way. This affected the extension, where one runner serves many runs.
- Add `@project <file or folder> [dotnet build arguments]`: builds the project and references its output, so a script cannot run against a stale build.
- Bypassing global query filters now also works for a `DbContext` registered by the application's own services (`AddDbContext`), not only for one built from the profile's provider.
- Add a Claude skill in `skill/linqrunner/` that teaches Claude to run scripts with `linqrunner` against a project's built code, in place of throwaway test programs.
- Remove the runner's `execute` argument. The runner is now the engine and JSON-RPC server only; `linqrunner` replaces `LinqRunner execute`.

## 1.6.1

- Fix DB scripts failing with "Could not locate DbContextOptionsBuilder<>" for .NET 10 ASP.NET Core apps. The .NET 10 SDK no longer copies framework-provided packages such as `Microsoft.Extensions.*` beside the app, so the runner now also resolves assemblies from the shared frameworks listed in the app's `runtimeconfig.json`.
- Report the underlying load failure, with the EF Core and .NET versions, when an EF Core type cannot be loaded.

## 1.6.0

- Teach GitHub Copilot the `.linqc`/`.csxc` collection and `.linqnb`/`.csxnb` notebook formats, including complete examples and when to suggest each file type.
- Add a **Run Another LINQ Tool Script** Copilot tool (`#linqRun`) that runs C# with a profile, after your confirmation, and returns the value, `Dump()` output, console output, diagnostics, and generated SQL, so Copilot can check its queries against your code and data.
- Add a **Create Another LINQ Tool File** Copilot tool (`#linqCreate`) that builds and opens a valid collection, notebook, or script from plain queries. It never overwrites existing files.

## 1.5.2

- Give each open `.linqc` collection its own runner process, so running or completing `.linq` scripts with a different profile no longer kills a block mid-execution or forces a cold restart on every profile switch.
- Support Markdown cells in collections: they are saved with a `markdown` role, skipped by Run All and Clear, excluded from script numbering, and never converted to C# on save. Older files open unchanged.
- Keep the namespaces and prelude blocks as code cells when a Markdown cell is inserted above them or a block is changed to Markdown.
- Assign fresh ids to copied or pasted `.linqnb` cells immediately, so cell debugging maps breakpoints and stack frames to the right cell and pasted cells do not inherit execution counters.
- Label stateful notebook counters restored from disk or left by a restarted or cancelled kernel as saved results, and only show **Last execution** for cells the current kernel ran.
- Write only the executing cell's source when running a stateful notebook cell; all sources are still written when debugging.
- Document that editing a notebook's profile requires **Restart Kernel**.

## 1.5.1

- Add `.linqnb` and `.csxnb` stateful C# notebooks with Markdown cells, per-notebook kernels, shared variables/imports/DbContext, ordered execution, live completion, saved outputs, restart controls, and cell debugging.
- Start new notebooks with an editable `@namespace System.Text` block with namespace-name IntelliSense and two code examples, without a prelude or default Notes Markdown cell.
- Preserve code, Markdown, latest results, and execution counts in XML; reopening keeps saved outputs but starts a fresh kernel. Clearing outputs does not reset live variables.
- Isolate notebook cancellation and restart, stop Run All at the first failure, and fix a runner restart race that could dispose a replacement connection.
- Make New File labels descriptive for single scripts, independent query collections, and stateful notebooks.
- Document stateful notebook execution and debugger limitations, and add format, session lifecycle, cancellation-isolation, and native notebook/debugger regression checks.

## 1.5.0

- Add `.linqc` and `.csxc` script collections: native VS Code notebooks backed by XML, with collection-wide profiles and independently runnable script blocks.
- Add an editable namespaces block with `@namespace` directives, a working example, and profile-aware IntelliSense, plus a shared prelude rerun before each script block.
- Run and debug individual blocks with toolbar actions, Shift+Enter, and F5, including cell breakpoints, stepping, source navigation, and local-variable inspection.
- Display expandable results beneath blocks, including nested values, `Dump()` output, console output, diagnostics, and SQL, with an optional results-panel destination.
- Save the latest results inside collection files, flag results whose inputs have changed, and provide per-block and collection-wide clear actions.
- Add XML/UI switching with unsaved-change protection and Collapse/Expand controls for code blocks.
- Create untitled collections from New File, Explorer, or the Command Palette, with selected-folder support, collision-safe names, and descriptive script/collection entries.
- Expand both usage guides with collection walkthroughs, runtime and SDK requirements, security guidance, and troubleshooting; add collection format tests, native notebook/debugger integration checks, and package validation.

## 1.4.1

- Stop creating auto-generated Markdown instruction files in opened workspaces.

## 1.4.0

- Redesign the profile configuration editor with a pinned profiles bar and General, References & Code, Database, and Advanced tabs.
- Add a guided database connection builder for SQLite, SQL Server, PostgreSQL, and MySQL, with the raw connection string still editable under Advanced.
- Detect `DbContext` types from the configured DLLs and referenced project assemblies in the same output folder, offered as suggestions via a Detect button.
- Give GitHub Copilot the `.linq`/`.csx` format and available profiles through auto-applied workspace instructions and a language-model tool.

## 1.3.0

- Add source-level debugging for saved or unsaved `.linq` and `.csx` scripts, including breakpoints, stepping, variables, profile preludes, and the existing result display.
- Run `.linq` and `.csx` scripts with Alt+X as well as Shift+Enter.
- Add a `.linq (C#/LINQ script)` New File entry that opens a runnable untitled script without requiring a save; existing `.csx` files remain supported.
- Add a shared C# Script file icon for `.linq` and `.csx` files.
- Improve cold-start performance by reusing .NET runtime discovery, NuGet outputs, and assembly metadata.

## 1.2.1

- Replace target-specific runner binaries with one .NET 8 roll-forward runner that launches on the runtime selected for the active profile.
- Isolate profile dependency sets by automatically restarting the runner when assemblies, packages, providers, or EF versions change.
- Detect and validate EF Core dependency families, add an optional profile EF version, and restore a missing Microsoft provider at the matching version.
- Add profile-aware C# autocomplete for preludes, imports, referenced DLLs, NuGet packages, and configured `DbContext` types.
- Add completion for `@profile`, `@namespace`, and LINQPad `<Namespace>` metadata, and recognize LINQPad query headers as XML without disrupting C# completion below them.

## 1.2.0

- Replace the six platform-specific self-contained runners with portable .NET 10 and .NET 11 runners, substantially reducing the extension package size.
- Use the Microsoft .NET Install Tool to reuse or acquire the matching runtime; .NET 10 LTS is the default.
- Detect the target framework of configured assemblies and select .NET 11 when a profile references a `net11.0` project.
- Add an Automatic / .NET 10 / .NET 11 runtime selector to the profile editor for explicit per-profile control.
- Restore profile NuGet packages for the selected runner framework. NuGet-enabled profiles still require a compatible SDK because package resolution currently invokes `dotnet build`.

## 1.1.0

- Bundle self-contained .NET 11 runners for Windows, Linux, and macOS on x64 and ARM64, removing the .NET installation requirement for extension users.
- Support LINQPad query headers and per-script namespaces, plus `@kind`, `@query`, and `@namespace` directives. Program queries invoke parameterless sync or async `Main` methods while Expression and Statements queries retain dynamic final-expression behavior.
- Make nested objects and collections in results and `Dump()` output expandable and keyboard-navigable.
- Prefer RID-specific managed package assets when loading user dependencies, preventing unsupported facade assemblies such as the root `Microsoft.Data.SqlClient.dll` from being loaded.
- Add persistent Ctrl+wheel zoom and mouse/keyboard-resizable columns to the result preview.

## 1.0.5

- Added a Cancel button while scripts run, with a forced runner stop fallback for non-cooperative infinite loops.

## 1.0.4

- Capture SQL commands executed by EF Core and show them in collapsed, expandable sections beneath query results and dumps.

## 1.0.3

- Added theme-aware C#-style syntax highlighting for `.linq` and `.csx` files by reusing the installed C# TextMate grammar.
- Added highlighting for a first-line `@profile <name>` directive without changing the script source.
- Prevented C# syntax diagnostics from flagging ALT-specific script constructs, including a final expression without a trailing semicolon.

## 1.0.2

- Bundle the `vscode-jsonrpc` runtime dependency in the packaged extension so commands are available after installing from a VSIX or the Marketplace.
- Run scripts with the selected (active) profile instead of the default profile.
- Support a first-line `@profile <name>` directive to override the profile for a single run.

## 1.0.1

- Explicitly activate the extension when any contributed command is invoked.
- Activate after VS Code startup so contributed commands are always registered.
- Continue activation if legacy profile migration fails.

## 1.0.0

- Initial release of the VS Code extension and self-contained .NET runner.
- Run `.linq` and `.csx` C# LINQ scripts directly from VS Code.
- Support execution profiles for assemblies, imports, NuGet packages, and EF Core contexts.
