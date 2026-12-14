# linqrunner skill for Claude

This skill lets Claude run small pieces of C# against your .NET application's real code and database while it works, so it can check how something behaves instead of inferring it from reading the source.

Without it, when Claude needs to know what a method returns or what a table holds, it either guesses or adds a throwaway console project, test, or endpoint to your repository. With it, Claude writes a few lines, runs them against your built application, and reads the answer. For example:

| You ask | Claude does |
| --- | --- |
| "What does `PlaceOrderHandler` return for order 42?" | Calls the handler with the application's own services and configuration, and shows the result. |
| "Why does the dashboard show no assets for this tenant?" | Queries through your EF Core `DbContext`, shows the rows and the SQL that ran, and points out a query filter that hides them. |
| "Did my change fix the rounding bug?" | Rebuilds the project and runs the changed method on the failing input. |
| "Add three test customers with open invoices." | Writes them through your model, or tries the code first with everything rolled back. |
| "How many orders have a null ship date?" | Runs the query and answers with the number, with no script left behind. |

It works by driving [`linqrunner`](../cli/README.md), a command-line tool that runs C# scripts against a project. The skill, [skills/linqrunner/SKILL.md](skills/linqrunner/SKILL.md), tells Claude when to use the tool and how; you do not need to know the tool yourself.

## Install

From a terminal, with Claude Code 2.1.275 or later:

```powershell
claude plugin install linqrunner --marketplace NicoARD/another-linq-tool
```

Claude Code fetches the plugin from GitHub itself, so you do not need a copy of this repository. In the terminal version of Claude Code the same works as `/plugin install linqrunner --marketplace NicoARD/another-linq-tool`; the VS Code extension has no `/plugin` command, so use the terminal line there. Start a new session afterwards.

Update it later with `claude plugin update linqrunner@another-linq-tool`.

The skill does not contain the `linqrunner` command. When the command is missing, Claude installs it with `dotnet tool install --global linqrunner` the first time the skill is used; that needs the .NET 8 SDK or newer (see the [command-line tool's README](../cli/README.md#install)).

For claude.ai or the Claude desktop app, zip the `skills/linqrunner` folder and upload it under **Customize > Skills**.

### By hand

Copy the `skills/linqrunner` folder to one of the places Claude Code loads skills from:

| Scope | Location |
| --- | --- |
| Every project on this machine | `~/.claude/skills/linqrunner/` |
| One repository, shared with its team | `<repository>/.claude/skills/linqrunner/` |

```powershell
Copy-Item -Recurse skill/skills/linqrunner "$env:USERPROFILE\.claude\skills\linqrunner"
```

Start a new Claude Code session afterwards. Claude picks the skill up on its own when a task calls for it; you can also ask for it by name ("use linqrunner to check what this returns").

## What Claude does with it

- Sets a repository up once by writing a profile file, `.linqrunner/default.linq`, that names the startup project (`@project`), takes the application's own services (`@host`), and names its `DbContext` (`@context`). It tells you when it creates this file; commit it or ignore it as you prefer. In a repository with several applications it writes one profile per application.
- Looks names up with `--describe` before writing a script, then pipes the script to `linqrunner -`, so nothing else is left in the repository.
- Calls handlers and services with their real dependencies, queries the database and shows the SQL, adds test data, and tries code that writes under `--rollback` so the data is left as it was.
- Uses it in place of a quick Python script for one-off calculations in a .NET repository.
- Shows results in the reply as Markdown tables, and follows the format you ask for.
- Reads freely, writes only when asked or under rollback, and asks before anything that reaches outside the database.

Scripts run your application's real code with your permissions. The cautions in the [command-line tool's security notes](../cli/README.md#security) apply to scripts Claude writes as much as to your own.

## Changing the skill

Edit `SKILL.md`. The plugin's version in `.claude-plugin/plugin.json` is kept equal to the command-line tool's, and people who installed the plugin get the new text when that number changes; a hand-copied skill is replaced by copying the file again. When the command-line tool gains or changes a directive or option, update the skill's tables with it; the skill restates them so Claude does not need this repository to use the tool.
