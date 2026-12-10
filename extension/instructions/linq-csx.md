# Another LINQ Tool — authoring guide

This guide describes the exact file formats used by the **Another LINQ Tool** VS Code
extension: single scripts (`.linq`/`.csx`), script collections (`.linqc`/`.csxc`), and
stateful notebooks (`.linqnb`/`.csxnb`). The single-script sections come first. These files are *not* standard LINQPad `.linq` files or
plain C# script (`.csx`) files — derive behavior only from what is documented here.

Both extensions map to the same language (`linq-csx`) and have identical semantics.
A file is executed by the bundled .NET runner via Roslyn C# scripting.

## File layout

A file is, in order:

1. An **optional metadata header** (see below) that must appear before any C# code.
2. The **C# body**.

The metadata header is one of two mutually-usable styles. Blank lines are allowed
inside it. Header/directive lines are masked before compilation, so they never shift
the line numbers of the C# body (breakpoints stay aligned).

### Style A — LINQPad XML query header

```xml
<Query Kind="Program">
  <Namespace>System</Namespace>
  <Namespace>System.Linq</Namespace>
</Query>
```

- Must start at the beginning of a line and be closed with `</Query>`.
- `Kind` attribute: `Expression`, `Statements`, or `Program`. Missing/empty ⇒ dynamic.
  Any other value is a hard error.
- Each `<Namespace>` element adds a `using` for the body.

### Style B — native directives

One directive per line, optionally prefixed with `//`. Directives must come before the
C# body; parsing stops at the first non-blank, non-directive line.

```csharp
@kind Program
@namespace System.Linq
@profile Northwind
```

- `@kind <Expression|Statements|Program>` — sets the query kind (`@query` is an alias).
- `@namespace <Namespace>` — adds a `using`; repeatable.
- `@profile <name>` — **extension-only** directive. Selects the execution profile for
  this file, overriding the currently-active profile. It is consumed by the extension
  and never reaches the C# compiler. Use the `another-linq-tool_getProfiles` tool to see
  which profile names are valid.
- Profile-building directives — **extension-only**, `.linq`/`.csx` scripts only. They let
  a script define its own profile: `@assembly <path>`, `@package <id>[@version]`,
  `@appsettings <path>` and `@service <Namespace.Type.Method>` are repeatable;
  `@context <type>`, `@provider <sqlite|sqlserver>`, `@connection <connection string>`,
  `@factory <Namespace.Type.Method>`, `@framework <net10.0|net11.0>` and `@efcore <version>`
  take one value. Relative paths resolve from the script's folder. Without `@profile` the
  script runs with only these settings and the active profile is ignored; with `@profile`
  they extend that profile. Prefer `@profile` when a suitable saved profile exists, and
  never write a real connection string into a file.

## Query kinds

- **Expression** / **Statements** — run *dynamically* as a C# script and are
  interchangeable. Statements execute top-to-bottom; a final expression on the last line
  **without a trailing semicolon** is captured and displayed as the result.
- **Program** — you must define an entry method `Main` (it may be `void`, return a value,
  be `async Task`, or `async Task<T>`). The runner invokes it automatically. You may
  declare additional types and methods in the file.

## Always-available API

These namespaces are imported implicitly (in addition to profile/`@namespace` imports):
`System`, `System.Linq`, `System.Collections.Generic`, `System.Threading.Tasks`,
`System.Text`, `LinqRunner.Api`.

- `Dump()` — an extension method on any value that renders it inline in the result panel
  with an optional label, e.g. `value.Dump("label")`. It **returns its input**, so it is
  chainable and can be used mid-expression.
- `Db` — present only when the active profile defines a database. It is the profile's
  strongly-typed EF Core `DbContext`, exposed unqualified, e.g. `Db.Customers.Where(...)`.
- `Services` — present only when the active profile configures application services. It is a
  scoped `IServiceProvider` built from the application's own registrations, e.g.
  `Services.GetRequiredService<OrderService>()`. `Db` comes from the same scope, so services
  that inject the context share the instance. `Microsoft.Extensions.DependencyInjection` and
  `Microsoft.Extensions.Configuration` are imported for it.

## Profiles

Execution context is supplied by a **profile** (the active one, or the one named in a
`@profile` directive). A profile can contribute:

- `targetFramework` (`net10.0` / `net11.0`) and optional `efCoreVersion`
- `assemblies` — referenced DLL paths
- `imports` — extra `using` namespaces
- `packages` — NuGet packages restored before running
- `prelude` — C# source prepended to the script body
- an EF Core `DbContext` (`context` type, `provider`, connection string, optional
  context factory) surfaced as `Db`
- application services (`appSettings` JSON files and `services` registration methods)
  surfaced as `Services`

Connection strings live in VS Code Secret Storage, never in the file or settings JSON.

**Before writing code that depends on profile types, imports, packages, or `Db`, call the
`another-linq-tool_getProfiles` language model tool** to discover the available profiles
and their exact configuration. Do not guess profile names or their contents.

## Choosing a file type

| Need | File | Why |
| --- | --- | --- |
| One quick query or experiment | `.linq` | Simplest; run with Shift+Enter or Alt+X |
| A set of related, reusable queries (e.g. "order debugging queries") | `.linqc` collection | Each query runs on its own with shared setup; results are saved per query |
| Step-by-step exploration where later steps use earlier results | `.linqnb` notebook | Cells run in order and share variables, like Jupyter |

When the user is testing, debugging, or repeatedly checking data while working on code,
suggest saving the queries as a `.linqc` collection so they can rerun them later.

## Tools

- `another-linq-tool_getProfiles` — this guide plus the configured profiles. Call it first.
- `another-linq-tool_runScript` — runs `.linq` source with a profile and returns the value,
  `Dump()` output, console output, diagnostics, errors, and generated SQL. Use it to
  check that a query compiles and returns sensible data before putting it in a file.
  Prefer read-only queries; never change data unless the user explicitly asked.
- `another-linq-tool_createFile` — creates and opens a valid `.linqc`, `.linqnb`, or
  `.linq` file from plain cells. **Prefer it over writing collection or notebook XML by
  hand**: it generates cell ids and the required structure, and never overwrites files.

## Script collections (`.linqc` / `.csxc`)

A collection is a VS Code notebook made of:

1. **Namespaces block** — `@namespace X` lines (one per line) applied to every query.
2. **Shared prelude** — C# rerun before *every* query (helper methods, common variables).
3. **Script cells** — independent queries. Each runs in a fresh submission with the
   profile prelude, the namespaces, and the shared prelude. Variables are **not** shared
   between script cells.
4. Optional **Markdown cells** anywhere, for notes. They never run.

The whole collection uses one profile (the `profile` attribute; empty means the active
profile). Each script cell follows the single-script rules above: a final expression
without a semicolon is displayed, and `Dump()` and `Db` are available.

File format (UTF-8 XML):

```xml
<?xml version="1.0" encoding="UTF-8"?>
<Collection version="1" profile="Northwind" outputLocation="inline">
  <Namespaces></Namespaces>
  <NamespaceSource>@namespace System.Text
@namespace MyApp.Domain</NamespaceSource>
  <Cell id="0b6f2c1e-6f1d-4a8e-9b1a-1d2a3c4b5e60" role="prelude">
    <Source>var since = DateTime.UtcNow.AddDays(-30);</Source>
  </Cell>
  <Cell id="5c1d7e2f-3a4b-4c5d-8e9f-0a1b2c3d4e5f" role="markdown">
    <Source>## Recent orders</Source>
  </Cell>
  <Cell id="9a8b7c6d-5e4f-4a3b-2c1d-0e9f8a7b6c5d" role="script">
    <Source>Db.Orders.Where(o =&gt; o.CreatedAt &gt; since).OrderByDescending(o =&gt; o.CreatedAt).Take(20)</Source>
  </Cell>
</Collection>
```

Rules:

- Root `<Collection version="1">`; `outputLocation` is `inline` or `panel`.
- Exactly **one** `role="prelude"` cell, and it must be the first non-Markdown cell (it may
  be empty). All later code cells are `role="script"`. Markdown cells use `role="markdown"`.
- Every cell needs a unique `id` (use GUIDs).
- `<Source>` is text: XML-escape `<`, `>`, and `&` as `&lt;`, `&gt;`, `&amp;`.
- `<Output>` elements and `inputHash` attributes hold saved results; never write them.
- No DTDs or entity declarations.

## Stateful notebooks (`.linqnb` / `.csxnb`)

A notebook is a Jupyter-style sequence of C# and Markdown cells sharing one live kernel
per notebook: variables, `using`s, methods, and `Db` defined in one cell are visible to
the cells run after it. Cells should be written to run top to bottom. The convention is
a first cell of `@namespace` lines, then setup, then exploration cells. A final
expression without a semicolon is displayed under the cell.

```xml
<?xml version="1.0" encoding="UTF-8"?>
<Notebook version="1" profile="Northwind">
  <Cell id="a1b2c3d4-0000-4000-8000-000000000001" language="csharp">
    <Source>@namespace MyApp.Domain</Source>
  </Cell>
  <Cell id="a1b2c3d4-0000-4000-8000-000000000002" language="markdown">
    <Source># Customers without orders</Source>
  </Cell>
  <Cell id="a1b2c3d4-0000-4000-8000-000000000003" language="csharp">
    <Source>var idle = Db.Customers.Where(c =&gt; !c.Orders.Any()).ToList();</Source>
  </Cell>
  <Cell id="a1b2c3d4-0000-4000-8000-000000000004" language="csharp">
    <Source>idle.GroupBy(c =&gt; c.Country).Select(g =&gt; new { g.Key, Count = g.Count() })</Source>
  </Cell>
</Notebook>
```

Rules: root `<Notebook version="1">`; each cell has a unique `id` and
`language="csharp"` or `language="markdown"`; XML-escape `<Source>` text; never write
`<Output>` or `executionOrder`. Changing a notebook's profile requires **Restart Kernel**.

