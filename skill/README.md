# Claude skill

[linqrunner/SKILL.md](linqrunner/SKILL.md) teaches Claude to use the [`linqrunner` command-line tool](../cli/README.md) while working in a .NET codebase. When Claude wants to know what a method returns, whether a change behaves as intended, or what SQL a query produces, it writes a short script and runs it against the project's built assemblies, instead of adding a throwaway console project, test, or endpoint.

## Install

1. Install `linqrunner` so it is on your PATH (see the [command-line tool's README](../cli/README.md#install)). The skill only describes how to use the tool; it does not contain it.
2. Copy the `linqrunner` folder to one of the places Claude Code loads skills from:

   | Scope | Location |
   | --- | --- |
   | Every project on this machine | `~/.claude/skills/linqrunner/` |
   | One repository, shared with its team | `<repository>/.claude/skills/linqrunner/` |

   ```powershell
   Copy-Item -Recurse skill/linqrunner "$env:USERPROFILE\.claude\skills\linqrunner"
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

Edit `SKILL.md` and copy it over the installed one. When the command-line tool gains or changes a directive or option, update the skill's tables with it; the skill restates them so Claude does not need this repository to use the tool.
