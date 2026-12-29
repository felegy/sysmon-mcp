# Compatibility

What stays the same from version to version, so that you can build on it, and what can change at any time.

## The promise

It starts with 1.0.0 and holds within a major version: an update from 1.0 to 1.7 does not break what is on the left. Until then a
new minor version (0.11 to 0.12) can break it, and its release notes say what to do.

| Stays the same | Can change in every release |
|---|---|
| Names, types, units and meaning of tools, arguments and fields, and which fields are always there. `tools/list` describes them | Texts: `reasons`, `notes`, hook messages, log lines, tool descriptions |
| `ok`, `warn` and `critical`, and the resource `sysmon://health` | Default thresholds and other defaults except the address, and so the moment when the status changes |
| Environment variables, names of thresholds, command line, exit codes | Which commands the hooks refuse at `critical` |
| Hook files that are already installed work with a newer binary | Which of the other fields a short answer has. `detail: true` has all of them, but `truncated` in `events` only when older events match too |
| A newer version reads the `events.jsonl` of an older one | Limits for connections, subscribers and request sizes |
| The MCP versions that the server accepts | |
| The default address `tcp://127.0.0.1:8765` and the path `/mcp` | |

New tools, fields, values, settings and MCP versions can be added at any time.

**The exception** is a security fix that is not possible without a break. The release notes then start with it.

## If you write a script

- Read `status`. Do not search in the text of `reasons`.
- Call `health`, `containers` and `events` with `detail: true`.
- Ignore fields and values that you do not know.
- Set the thresholds that your work depends on yourself.

## Version numbers

| The release contains | Before 1.0.0 | From 1.0.0 on |
|---|---|---|
| Something from the left side that is gone, renamed or different | minor | major |
| Something new, or another default, limit or form of the short answers | minor | minor |
| A security fix | minor | patch, or minor if it breaks something |
| Only other fixes and changed texts. A command that the hooks refused or allowed by mistake is a fix | patch | patch |

Only the latest release gets fixes, see the [security policy](../SECURITY.md).
