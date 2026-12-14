# Engine

linqrunner runs a few lines of C# against your own .NET application, with no project around them: a script can call the application's services, query its database through EF Core, and show the result. This folder is the part that does the running, the execution engine behind the `linqrunner` command and the Another LINQ Tool extension. It compiles and runs C# scripts with Roslyn, loads application assemblies and NuGet packages, builds the application's services and `DbContext`, captures EF Core SQL, and serializes results into a bounded, display-ready shape.

It is used in two ways:

- **As a process**, by the [VS Code extension](../extension/README.md). Started with no arguments, it serves JSON-RPC over standard input and output.
- **As a library**, by the [command-line tool](../cli/README.md), which references this project and calls the engine in-process.

It has no command line of its own. To run a script from a terminal, use the command-line tool.

## JSON-RPC methods

Messages are header-delimited JSON-RPC 2.0 with camel-cased properties.

| Method | Purpose |
| --- | --- |
| `initialize` | Returns the protocol version and the runtime the runner is on. |
| `execute` | Compiles and runs a script; returns value, dumps, diagnostics, error, console output, and SQL. Cancellable. |
| `complete` | Semantic completion at a position, or the list of available namespaces. |
| `discoverContexts` | Lists the `DbContext` types found in a set of assemblies. |
| `notebookVariables` | Names of the variables alive in the stateful notebook session. |
| `ping` | Liveness check. |
| `shutdown` | Exits the process. |

`execute` and `complete` take the script source plus the resolved settings: `assemblies`, `imports`, `packages`, `context`, `provider`, `connectionString`, `contextFactoryType`, `contextFactoryMethod`, `efCoreVersion`, `appSettings`, and `services`. The parameter and result types are in [Rpc/RunnerService.cs](LinqRunner/Rpc/RunnerService.cs) and [Results/ResultModels.cs](LinqRunner/Results/ResultModels.cs).

## Layout

```text
Api/        What scripts see: Dump(), the Db and Services globals, Program entry point
Scripting/  Compilation, execution, completion, script headers and directives
Loading/    Application assembly loading and dependency resolution
Nuget/      Package restore
Data/       DbContext construction, service host, EF Core version policy, SQL capture
Results/    Result model and serialization
Rpc/        JSON-RPC host and method surface
```

## Design notes

- Application assemblies load into the default load context from memory, so their files are not locked. A process cannot unload them, so picking up a new build means a new runner process. The extension does this automatically.
- EF Core, the database provider, and the `Microsoft.Extensions.*` libraries are always the application's own copies, reached by reflection. The runner references none of them, which keeps type identity consistent with the user's code.
- The project targets .NET 8 and rolls forward to the newest installed runtime, so one build serves applications on later versions.

## Build and test

```powershell
dotnet build runner/LinqRunner
cd extension
npm run test:stateful
```
