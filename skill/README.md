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

- Builds the project, references its output DLL with an `@assembly` directive, and pipes a script to `linqrunner -`, so nothing is left in the repository.
- Resolves services from the application's own registrations (`@service`, `@appsettings`) and queries its `DbContext` (`@context`), with `--sql` to see the generated SQL.
- Reads only by default, and asks before running anything that writes data or calls an external system.

Scripts run your application's real code with your permissions. The cautions in the [command-line tool's security notes](../cli/README.md#security) apply to scripts Claude writes as much as to your own.

## Changing the skill

Edit `SKILL.md` and copy it over the installed one. When the command-line tool gains or changes a directive or option, update the skill's tables with it; the skill restates them so Claude does not need this repository to use the tool.
