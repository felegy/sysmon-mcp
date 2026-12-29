---
name: compatibility
description: Keep sysmon-mcp compatible for the people, scripts and hooks that rely on it. Use when a change renames, removes or redefines a tool, argument, field, value, setting, threshold, option, exit code, hook file, event format or MCP version, when a default changes, when choosing a version number, and before a release to compare it with the last one.
---

# Keep it compatible

Read [docs/compatibility.md](../../../docs/compatibility.md) first: it is the promise to keep. A change on its left side is **breaking**, a change
on its right side is **changed behaviour**. Use the same words in pull requests and release notes.

Before 1.0.0 breaking is allowed. Avoid it all the same: scripts, installed hook files and running agents do not read release notes, and what
breaks there often does so silently.

## 1. Compare with the last release

Build the binary (`run-checks` skill), then:

```bash
bash .claude/skills/compatibility/scripts/compare-surface.sh X.Y.Z out/sysmon-mcp   # X.Y.Z is the last release; the script downloads it
```

| Line | Meaning |
|---|---|
| `LOST` | Breaking; the exit code is 1. Go to step 2 |
| `CHANGED` | Another default or limit of an argument: changed behaviour |
| `NEW` | Allowed. Look at the name once more, because it stays |

It compares names, types, values, what is always there and what can be `null`, MCP versions, options, variables, thresholds, exit codes, the
commands in the hook files, and whether the new version reads the events of the old one.

The script does not see the rest. Look for it in the diff:

- **Breaking:** the same name with another meaning, unit or calculation; a setting that reads its value in another way or moves to another
  file; another default address (`DefaultListen` in `SysMonConfig.cs`; the script always sets its own); kill events of an old `events.jsonl`
  that are not read any more (the script has only status and service events)
- **Changed behaviour:** another default of a setting or threshold (not of the address), another limit, a command that the hooks
  refuse or allow now

## 2. Change it without breaking

| Wanted | Way |
|---|---|
| Another name for a field | Add the new name and keep the old one with the same value. A short answer needs the old one only if it was always there |
| Another name for an argument, a setting or a threshold | Accept both; the new one wins. For a setting log one `warn` at the start when the old name is used |
| Another meaning or unit | A new name. The old one keeps its meaning |
| Remove a field or tool that is no longer useful | Mark it as old and keep it until the next major version |
| A new option for the hooks | Make it optional: the commands in the installed files do not have it |
| Another format of `events.jsonl` | Only add keys, and accept lines without them. Put a line of the old format into `EventStoreTests` |
| Drop an MCP version | Only in a major version, also if the specification has dropped it |

"Old" means: the documentation and `Details` of the tool name it, with the new name next to it. Then run the comparison again: nothing may be `LOST`.

## 3. If it has to break

- That is the user's decision. Say what breaks, for whom, and what the way without a break would cost.
- From 1.0.0 on it waits for the next major version. Collect such changes in an issue. The only exception is a security fix that is not possible
  otherwise.
- The pull request says **Breaking** and what users have to do (`ship-change` skill). The release notes start with it (`cut-release` skill).
- If the promise itself changes, change `docs/compatibility.md` in the same pull request.

## 4. Version number

The table is in [docs/compatibility.md](../../../docs/compatibility.md#version-numbers). Take the whole diff since the last release, not only the last
pull request: one breaking change decides for all.
