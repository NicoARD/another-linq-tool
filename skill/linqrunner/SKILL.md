---
name: linqrunner
description: Run C# against a .NET project's real code with the `linqrunner` command, treating the codebase as a set of utilities you can call. Use this in any .NET repository whenever you would otherwise write a throwaway console app, scratch unit test, temporary endpoint, or a quick Python script - to call a method, handler, or service and see what it returns; verify a change; reproduce a bug; query or inspect the database through the app's EF Core DbContext; see generated SQL; add or reset test data; try a NuGet package; or do a one-off calculation or data fix-up. Also use it when the user asks to run, try, check, poke at, seed, or verify part of a C# project, or mentions `.linq` scripts or linqrunner.
---

# linqrunner

`linqrunner` runs a short C# script inside the user's application: it builds the project, starts the app's own dependency injection container and configuration without starting the app, and hands the script two globals, `Services` and `Db`. Whatever the codebase can do, a few lines can call, with real inputs and real data. Nothing is added to the repository and nothing needs cleaning up.

Use it to find out or to do something once. When a behaviour should stay verified, also write a real test.

## Set up once per repository

1. Check the tool: `linqrunner --version`. If it is missing, tell the user: it is a `dotnet tool` built from the AnotherLinqTool repository (see that repository's `cli/README.md`) and is not on NuGet.org. Ask before falling back to temporary code.
2. Look for `.linqrunner/default.linq` at the repository root. If it exists, the settings are already there: skip to step 4.
3. Otherwise write it. Find the startup project (the one with `Program.cs`, usually the API or web project) and the `DbContext` class, then:

   ```csharp
   // .linqrunner/default.linq
   @project src/Shop.Api
   @host
   @context Shop.Data.ShopDbContext
   @namespace Shop.Orders
   ```

   Paths are relative to the repository root. Tell the user you created this file, in one line; it is theirs to commit or ignore.
4. Confirm it loads and see what is available: `linqrunner --describe`.

Every script run from inside the repository now uses these settings. This is what makes later runs quick and keeps mistakes out: the paths, the context name, and the build are decided once.

What the lines mean:

- `@project <csproj or folder> [dotnet build arguments]` builds the project on every run (incremental, well under a second when nothing changed) and references its output, so a script never sees a stale build. Add `-c Release` or `-f net9.0` after the path when the default is not the one you want. The very first build of a session can take ten seconds or more while the build server starts.
- `@host` runs the app's `Program.cs` just far enough to build its services, the way `dotnet ef` does. The web server, background services, and code after `Build()` do not run. Configuration is the app's own: appsettings for the environment, environment variables, user secrets. The environment is `Development` unless `@environment <name>` says otherwise.
- `@context <type>` exposes that `DbContext` as `Db`, from the same scope as `Services`, so handlers and the script share one instance.
- `@namespace <Namespace>` is a `using` for every script. Add one line for each namespace you expect to use often.

With `@host` the application runs from the project's folder, as it does under `dotnet run`, whatever folder you run `linqrunner` from. A relative path in its settings (`Data Source=app.db`) is therefore the same file the application itself uses.

A class library with no `Program.cs` needs only `@project`. If `@host` reports that the app builds no host or fails during startup, drop it and name the registration methods instead: `@service Shop.Infrastructure.DependencyInjection.AddInfrastructure` plus `@appsettings src/Shop.Api/appsettings.json`.

## The routine

1. **Look names up, do not guess them.** `linqrunner --describe` lists the `Db` sets with their columns, the app's registered services, and the public types by namespace. `linqrunner --describe-type OrderService` prints a type's constructors, properties, and method signatures. One lookup is cheaper than a failed run.
2. **Write the script and pipe it in**, so no file is left behind:

   ```bash
   linqrunner - --format markdown <<'EOF'
   var handler = Services.GetRequiredService<CancelOrderHandler>();
   await handler.Handle(new CancelOrder(OrderId: 42), default)
   EOF
   ```

   In PowerShell: `@' ... '@ | linqrunner - --format markdown`. Options go after the `-`.
3. **Read the outcome.** Exit code 0: the result is on standard output. 1: the script failed, with a compile error (`<stdin>(line,col): error CS…`) or an exception on standard error; fix the script, or you have found the bug. 2: setup failed (a path, a build error, a service that would not load); fix the settings. Add `-v` for stack traces.
4. **Show the user** what you ran and what came back (see "Showing results").

Each run takes a few seconds, most of it the application starting. Put related questions in one script with several `Dump()` calls instead of running one script per question.

Results go to standard output. Everything else goes to standard error: errors, warnings, `--sql` output, and the `rolled back` notice. Capture both (`2>&1`) when you need the SQL.

## Writing a script

A script is ordinary C#: top-level statements, `await` anywhere, local functions, your own `record` and `class` declarations.

- **The last line decides what is shown.** An expression with no semicolon is the result: sequences become a table, objects a property list. End with a semicolon and nothing is shown.
- **`Dump()` shows values along the way.** It works on anything, takes an optional label, and returns its input: `orders.Dump("before").Where(...)`.
- **Project to what matters.** `Select(o => new { o.Id, o.Total, o.Status })` answers the question; a whole entity graph buries it.
- Already imported: `System`, `System.Linq`, `System.Collections.Generic`, `System.Threading.Tasks`, `System.Text`, plus `Microsoft.Extensions.DependencyInjection` and `Microsoft.Extensions.Configuration` with `Services`, and `Microsoft.EntityFrameworkCore` with `Db`. Add others with `@namespace` lines at the top of the script.
- Only `public` types and members are visible. Reach `internal` code through a public caller or reflection.
- Directives at the top of a script add to the profile (`@namespace`, `@package`) or replace a single value (`@connection`, `@environment`).

## Recipes

**Call a method or a handler.** Resolve it from `Services` so it gets its real dependencies; construct it by hand only when it has none. Pass the same request object the application would.

**See what a query does.** End with the query and add `--sql` to print the SQL EF Core ran. To see SQL without running it, end with `query.ToQueryString()`. `--bypass-query-filters` ignores global filters such as soft delete or tenant for every query in the script; `.IgnoreQueryFilters()` does it for one query.

**Try code that writes.** Add `--rollback`: the script runs inside a transaction on `Db` that is undone at the end, so you can run the handler, read the rows back in the same script to show the effect, and leave the database as it was. It covers that one context's connection only, not other contexts, files, messages, or HTTP calls. After `SaveChanges`, call `Db.ChangeTracker.Clear()` before reading back, so you see what the database holds and not the objects already in memory. The run ends with `rolled back: changes made through Db were not kept.` on standard error.

**Add test data.** The same kind of script, without `--rollback`. Build the entities, `Db.AddRange(...)`, `await Db.SaveChangesAsync()`, and end by reading back what was inserted. Prefer the application's own factories and services over hand-built rows, so the data is valid the way the app would have made it. Make it safe to run twice (check before inserting).

**Check a change.** Run the script, make the edit, run the same script again, and compare. `@project` rebuilds in between, and a build error is reported as a setup failure with the compiler's message.

**Compute or fix something up, where you might have used Python.** In a .NET repository, prefer this: the project's own types, parsers, and helpers are available, and `@package <id>[@version]` brings in any NuGet package. For a script that needs nothing from the project, add `--no-profile` to skip loading it.

**Keep a script.** Most are one-offs. When one is worth rerunning, save it as a `.linq` file where the user wants it; it picks up the same profile.

## Showing results

The user sees your reply, not the command's output, so put the result in the reply.

- Use `--format markdown`: tables and objects come out as Markdown, labels in bold, console output in a code block. Paste that into the reply as it is rather than retyping values.
- Include the script (in a `csharp` block) when the user would want to rerun or check it; for a routine lookup the result is enough.
- Lead with the answer to their question, then the data. Trim to the rows that matter and say how many there were.
- Quote errors exactly.
- If the user says how they like results (CSV, fewer columns, no script, a file instead of the chat), do that from then on. `--format csv` and `--format json` exist for the first; `--limit <rows>` caps long sequences (default 1000).

## Care with real systems

A script runs the application's actual code with the user's permissions against whatever the configuration points at.

- Before the first run, check which database and environment are in play (`@environment`, the connection string in the app's settings). If it looks like production or shared, stop and ask.
- Queries are always fine. Writing is for when the user asked for it (test data, a fix) or for a `--rollback` run. Anything that reaches outside the database, such as email, payments, queues, or external APIs, needs the user's go-ahead first, because a rollback does not undo it.
- Read a method before calling it: a harmless-looking query method can still call `EnsureCreated`, `Migrate`, or `SaveChanges`. If the side effect is small and local (creating an empty development database), go ahead and say so in the reply; otherwise ask first or use `--rollback`.
- `--check` compiles a script against the loaded settings without running it. It is worth the extra run before a script that writes and is not under `--rollback`; put the script in a scratch file outside the repository so the same text is checked and then run.
- Never put connection strings or secrets in a script, a profile file, or the reply. They come from the app's own configuration; to point at another database, pass `--connection` from an environment variable.

## When it fails

| Message | Cause and fix |
| --- | --- |
| A type or member does not exist | A guessed name. Use `--describe` / `--describe-type`. Or the type is not `public`. |
| `Services` or `Db` does not exist | No `@host`/`@service`, or no `@context`, in effect. Check the profile was found with `-v`. |
| Build failed | The project does not compile. Fix the code; the compiler output is in the message. |
| The app failed during startup, or built no host | `@host` could not use this app. Read the reported exception (often a missing setting); otherwise switch to `@service` + `@appsettings`. |
| A service cannot be resolved | With `@service`: a registration method is missing, add it. With `@host`: the app does not register it. |
| A relative file path points somewhere unexpected | With `@host` the app runs from its project folder. Without it (`@service`), it runs from your shell's current directory: run from the folder the app normally starts in. |

## Limits

- Scripts run to completion and their console output is shown once they finish, ahead of the `Dump()` output whatever the order in the script, so this is not the way to host a long-running server or a quick HTTP endpoint. Call the handler behind the endpoint directly instead.
- `@host` does not apply `launchSettings.json`, and nothing in the HTTP pipeline (`HttpContext`, middleware, the current user) exists. Supply what the code needs by hand.
- `@project`, `@host`, and profile files belong to the command-line tool. A script meant to also run in the VS Code extension needs `@assembly` and `@service` instead.
- Full option list: `linqrunner --help`.
