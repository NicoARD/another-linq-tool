---
name: linqrunner
description: Run C# against a .NET project's real code with the `linqrunner` command, treating the codebase as a set of utilities you can call. Use this in any .NET repository whenever you would otherwise write a throwaway console app, scratch unit test, temporary endpoint, or a quick Python script - to call a method, handler, or service and see what it returns; verify a change; reproduce a bug; query or inspect the database through the app's EF Core DbContext; see generated SQL; add or reset test data; try a NuGet package; or do a one-off calculation or data fix-up. Also use it when the user asks to run, try, check, poke at, seed, or verify part of a C# project, or mentions `.linq` scripts or linqrunner.
---

# linqrunner

`linqrunner` runs a short C# script inside the user's application: it builds the project, starts the app's own dependency injection container and configuration without starting the app, and hands the script two globals, `Services` and `Db`. Whatever the codebase can do, a few lines can call, with real inputs and real data. Scripts are piped in, so apart from one small settings file there is nothing to add to the repository and nothing to clean up.

Use it to find out or to do something once. When a behaviour should stay verified, also write a real test.

## Set up once per repository

1. Check the tool: `linqrunner --version`. If it is missing, install it with `dotnet tool install --global linqrunner` and tell the user in one line that you did; having this skill installed is the user's go-ahead for that. It is the [linqrunner package on NuGet.org](https://www.nuget.org/packages/linqrunner) and needs the .NET 8 SDK or newer. If the command is still not found afterwards, call it by its full path (`~/.dotnet/tools/linqrunner`) for this session: the tools folder is not on PATH in this shell. If the install fails (no SDK, no network, a private feed that hides NuGet.org), say why and ask before falling back to temporary code. Do not update an installed tool unless asked.
2. Look for a `.linqrunner` folder at the repository root or in the folder of the service you are working on. If a profile for your application is there, the settings are already made: skip to step 4.
3. Otherwise write `.linqrunner/default.linq`. In a repository with one application it goes at the root. In one with several applications or services it goes in the folder of the one you are working on (`services/Orders/.linqrunner/default.linq`), never at the root, where it would apply to all of them. Find the startup project (the one with `Program.cs`, usually the API or web project) and the `DbContext` class, then:

   ```csharp
   // .linqrunner/default.linq
   @project src/Shop.Api
   @host
   @context Shop.Data.ShopDbContext
   @namespace Shop.Orders
   ```

   Paths are relative to the folder that holds `.linqrunner`. Tell the user you created this file, in one line; it is theirs to commit or ignore.
4. Confirm it loads and see what is available: `linqrunner --describe -v`. With `-v` the first line names the profile file in use, or says `profile none`.

Every script run from inside the repository now uses these settings. This is what makes later runs quick and keeps mistakes out: the paths, the context name, and the build are decided once.

**A repository with several applications** needs one profile per application, not one for the repository. Either works:

- A `default.linq` inside each application's folder (`services/Orders/.linqrunner/default.linq`), used when you run `linqrunner` from inside that folder. Paths in it are relative to that folder.
- Named profiles at the root (`.linqrunner/orders.linq`, `.linqrunner/billing.linq`), chosen with `--profile orders`.

A profile is looked for in the script's folder and then each folder above it, and the nearest wins. Nothing else is ever picked up, so `--no-profile` is only needed to ignore a profile you know is there. A script piped in through `-` has no folder of its own, so the search starts in the shell's current directory: `cd` into the application's folder, or pass `--profile`.

What the lines mean:

- `@project <csproj or folder> [dotnet build arguments]` builds the project on every run (incremental, well under a second when nothing changed) and references its output, so a script never sees a stale build. Add `-c Release` or `-f net9.0` after the path when the default is not the one you want. The very first build of a session can take ten seconds or more while the build server starts.
- `@host` runs the app's `Program.cs` just far enough to build its services, the way `dotnet ef` does. The web server, background services, and code after `Build()` do not run. Configuration is the app's own: appsettings for the environment, environment variables, user secrets. The environment is `Development` unless `@environment <name>` says otherwise.
- `@context <type>` exposes that `DbContext` as `Db`, from the same scope as `Services`, so handlers and the script share one instance.
- `@namespace <Namespace>` is a `using` for every script. Add one line for each namespace you expect to use often.

**Make the profile fit the project.** A profile that only names the project leaves every script to rediscover the same things. As you learn them, add:

- An `@namespace` line for each namespace scripts keep needing: the handlers, the messaging or mediator types, the request and response types, the security or tenant types.
- Setup code below the directives. It runs before every script, so its variables and helper functions are available to each one. This is the place for whatever the application needs in order to behave as it does for a real request, such as acting as a known user in a known tenant:

  ```csharp
  // .linqrunner/default.linq
  @project src/Shop.Api
  @host
  @context Shop.Data.ShopDbContext
  @namespace Shop.Orders
  @namespace Shop.Security

  // Act as the seeded development admin, since no HTTP request supplies a user.
  Services.GetRequiredService<ICurrentUserAccessor>().Set(userId: 1, tenantId: 1);
  ```

  Keep it quick and free of side effects, since it also runs for a one-line query, and tell the user what identity you put there.

With `@host` the application runs from the project's folder, as it does under `dotnet run`, whatever folder you run `linqrunner` from. A relative path in its settings (`Data Source=app.db`) is therefore the same file the application itself uses.

**When the application is already running** (the user has it up under `dotnet run`, a debugger, or an orchestrator), leave it running. `@project` notices that the build output is in use, builds to `obj/linqrunner/` in the project's folder instead, and says so in a `note:` line. The script uses your current code; the running application keeps the build it started with. `--no-build` skips building and uses the existing output, and `--assembly <path to App.dll> --host` works with no project at all; with both of those the script sees the last build, not your latest edits.

When you work against the built DLL like this, put those settings in the service's profile too, so that no run has to repeat them. `@assembly` takes the place of `@project`:

```csharp
// services/Orders/.linqrunner/default.linq
@assembly src/Orders.Api/bin/Debug/net9.0/Orders.Api.dll
@host
@context Orders.Data.OrdersDbContext
```

A class library with no `Program.cs` needs only `@project`. If `@host` reports that the app builds no host or fails during startup, drop it and name the registration methods instead: `@service Shop.Infrastructure.DependencyInjection.AddInfrastructure` plus `@appsettings src/Shop.Api/appsettings.json`.

## The routine

1. **Read first, then look everything up in one go.** Read the code you are about to call (the handler, its request type, its validator), list every type the script will touch, and look them all up in a single command before writing anything. Each run costs a few seconds, so three guesses cost more than one lookup.
2. **How to look names up.** `linqrunner --describe-type OrderService` prints a type's constructors, properties, method signatures, and enum values; it is the lookup you will use most, and it can be repeated in one command (`--describe-type Order --describe-type OrderStatus`). `linqrunner --describe` gives the overview: the `Db` sets, the app's registered services, and the public types by namespace. Registrations a library makes in bulk (handlers, validators, example providers) appear as one line with a count, and `--describe-type <that interface>` lists them. In a large solution the overview lists namespaces with counts and sets without columns; `--describe-type <Namespace>` then lists the types in one namespace and `--describe-type <Entity>` the columns of one set. If the overview is still long, send it to a file outside the repository and search that. The first line of a `--describe-type` result is the type's full name, so it also tells you which `@namespace` line a type needs. One lookup is cheaper than a failed run.
3. **Write the script.** Pipe a short one in, so no file is left behind:

   ```bash
   linqrunner - --format markdown <<'EOF'
   var handler = Services.GetRequiredService<CancelOrderHandler>();
   await handler.Handle(new CancelOrder(OrderId: 42), default)
   EOF
   ```

   In PowerShell: `@' ... '@ | linqrunner - --format markdown`. Options go after the `-`.

   Put anything longer than a few lines in a scratch file outside the repository and run `linqrunner <file> --check` first. `--check` compiles without running, and fixing an error is then an edit to the file, not the whole script sent again. Run it from the application's folder or pass `--profile`, since a file outside the repository has no profile above it.
4. **Read the outcome.** Exit code 0: the result is on standard output. 1: the script failed, with a compile error (`<stdin>(line,col): error CS…`) or an exception on standard error; fix the script, or you have found the bug. 2: setup failed (a path, a build error, a service that would not load); fix the settings. Add `-v` for stack traces.
5. **Show the user** what you ran and what came back (see "Showing results").

**Keeping it quick.** The first run in a project takes a few seconds. It leaves a background process behind with the application loaded, so later runs take well under a second plus the build check. Nothing needs starting or stopping; the process ends by itself when idle and is replaced when a build changes the code.

- Put related questions in one script with several `Dump()` calls instead of running one script per question.
- Add `--no-build` when you have not edited the project's code since your last run. In a large solution the build check is the slowest part. Leave it off after any edit, or the script runs the old code.
- Add `-q` to leave notes and warnings out of the output, so there is nothing to filter.
- Static fields keep their values from one script to the next while the background process lives; services, `Db` and settings are fresh every run. When a result looks like it depends on an earlier script, or a script must read standard input, add `--no-server` to run in the foreground.

Results go to standard output. Everything else goes to standard error: errors, warnings, `--sql` output, and the `rolled back` notice. Capture both (`2>&1`) when you need the SQL.

## Writing a script

A script is ordinary C#: top-level statements, `await` anywhere, local functions, your own `record` and `class` declarations.

- **The last line decides what is shown.** An expression with no semicolon is the result: sequences become a table, objects a property list. End with a semicolon and nothing is shown.
- **`Dump()` shows values along the way.** It works on anything, takes an optional label, and returns its input: `orders.Dump("before").Where(...)`.
- **Project to what matters.** `Select(o => new { o.Id, o.Total, o.Status })` answers the question; a whole entity graph buries it.
- **Load first when a column is not plain.** A property stored as JSON or through a value converter cannot be used inside a query (`d.Data.Items.Count` fails with "could not be translated"). Filter on the plain columns, `await ...ToListAsync()`, then project in memory.
- Already imported: `System`, `System.Linq`, `System.Collections.Generic`, `System.Threading.Tasks`, `System.Text`, plus `Microsoft.Extensions.DependencyInjection` and `Microsoft.Extensions.Configuration` with `Services`, and `Microsoft.EntityFrameworkCore` with `Db`. Add others with `@namespace` lines at the top of the script.
- Only `public` types and members are visible. Reach `internal` code through a public caller or reflection.
- Directives at the top of a script add to the profile (`@namespace`, `@package`) or replace a single value (`@connection`, `@environment`).

## Recipes

**Call a method or a handler.** Resolve it from `Services` so it gets its real dependencies; construct it by hand only when it has none. Pass the same request object the application would.

**See what a query does.** End with the query and add `--sql` to print the SQL EF Core ran. To see SQL without running it, end with `query.ToQueryString()`. `--bypass-query-filters` ignores global filters such as soft delete or tenant for every query in the script; `.IgnoreQueryFilters()` does it for one query. In a multi-tenant application you will usually need it: a script has no signed-in user and so no tenant, and the tenant filter then matches nothing. Filter by the tenant column yourself to look at one tenant.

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

- Before the first run, check which database and environment are in play. Ask the context, which shows the server and database without revealing credentials:

  ```csharp
  var c = Db.Database.GetDbConnection(); new { c.DataSource, c.Database }
  ```

  Do not open the settings files to find this out; they hold the connection strings. If it looks like production or shared, stop and ask.
- Keep secrets out of the output: whatever a script prints ends up in the conversation. Do not `Dump()` or return columns that hold keys, secrets, tokens, or password hashes. Select the columns you need, or show a length or a yes/no in place of the value.
- Queries are always fine. Writing is for when the user asked for it (test data, a fix) or for a `--rollback` run. Anything that reaches outside the database, such as email, payments, queues, or external APIs, needs the user's go-ahead first, because a rollback does not undo it.
- Read a method before calling it: a harmless-looking query method can still call `EnsureCreated`, `Migrate`, or `SaveChanges`. If the side effect is small and local (creating an empty development database), go ahead and say so in the reply; otherwise ask first or use `--rollback`.
- `--check` compiles a script against the loaded settings without running it. It is worth the extra run before a script that writes and is not under `--rollback`; put the script in a scratch file outside the repository so the same text is checked and then run.
- Never put connection strings or secrets in a script, a profile file, or the reply. They come from the app's own configuration; to point at another database, pass `--connection` from an environment variable.

## When it fails

| Message | Cause and fix |
| --- | --- |
| A type or member does not exist | A guessed name. The error ends with a hint: the namespace the type is in (add that `@namespace` line), or the members the type really has. With no hint, the type is not `public` or not referenced; use `--describe` / `--describe-type`. |
| `Services` or `Db` does not exist | No `@host`/`@service`, or no `@context`, in effect. Check the profile was found with `-v`. |
| Build failed | The project does not compile. Fix the code; the compiler output is in the message. |
| Build failed with `file is locked by` / `MSB3026` / `MSB3027` | A running copy of the application holds the output and the automatic switch to `obj/linqrunner/` did not apply (another project's output is locked, say). Do not stop the user's application: use `--no-build`, or `--assembly <path to App.dll> --host`, and tell the user the script ran against the last build. |
| A query returns no rows, or `Single`/`First` throws, where data exists | A global query filter, usually tenant or soft delete, with no tenant set. Add `--bypass-query-filters`. For an empty sequence a `note:` line on standard error says when a filter applies to the entity, or that the rows are missing even with filters bypassed. |
| An empty result shows a single `Value` column | The rows were collected as `List<object>`, so there is no type to take columns from. Use `var` with `ToList()`, or a typed list. |
| `could not be translated` | The query uses a JSON or value-converted property, or a method EF Core cannot turn into SQL. Load the rows first (`ToListAsync`), then work in memory. |
| The application's log lines appear in the output | They are hidden unless `--logs` is given. If some still appear, the application writes to the console itself; ignore them or filter them out. |
| The app failed during startup, or built no host | `@host` could not use this app. Read the reported exception (often a missing setting); otherwise switch to `@service` + `@appsettings`. |
| A service cannot be resolved | With `@service`: a registration method is missing, add it. With `@host`: the app does not register it. |
| `The background process ended before the script finished` | The script ended or crashed the process (`Environment.Exit`, a stack overflow). It may have run in part. Fix the script, or run it with `--no-server` to see the crash itself. |
| A build or a delete fails because a file under the project is in use by `linqrunner` | A background process has a native library loaded. `linqrunner server stop` ends it; this is safe at any time. |
| A relative file path points somewhere unexpected | With `@host` the app runs from its project folder. Without it (`@service`), it runs from your shell's current directory: run from the folder the app normally starts in. |

## Limits

- Scripts run to completion and their console output is shown once they finish, ahead of the `Dump()` output whatever the order in the script, so this is not the way to host a long-running server or a quick HTTP endpoint. Call the handler behind the endpoint directly instead.
- `@host` does not apply `launchSettings.json`, and nothing in the HTTP pipeline (`HttpContext`, middleware, the current user) exists. Supply what the code needs by hand.
- Full option list: `linqrunner --help`.
