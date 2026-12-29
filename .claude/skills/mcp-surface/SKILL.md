---
name: mcp-surface
description: Checklist for changing what sysmon-mcp shows to agents and users. Use when adding or changing an MCP tool, argument, result field, health rule, threshold, environment variable (SYSMON_*) or hook text, and when the agent's context use matters.
---

# Change the MCP surface

Everything in the tool list and in a default result costs an agent context, in some clients in every session. A new field has to earn
its place.

## Rules

- **Tool list:** `Description` says in one sentence when to call the tool. Fields, units and rules go into `Details`, which `describe`
  returns. `ContextSizeTests` limits both; raise a limit only on purpose and say so in the PR.
- **Default results are compact.** `health`, `containers` and `events` leave out empty and null fields. A new field goes behind
  `detail: true` unless an agent needs it to act. A key figure that is unknown stays visible as `null`.
- **Unknown is not zero.** Missing or unreadable input gives `null`, never a made-up value.
- **Names** end in their unit (`_mib`, `_pct`, `_s`). Renaming or dropping a field is breaking; the `compatibility` skill has ways to avoid it.
- **Text from outside** (process, container, unit names) is untrusted. It goes through the existing cleaning before it reaches a hook
  text or a log line.
- **Never** read or return command lines or environments.
- **Hook texts** are short, and an unchanged state is not repeated.

## Where to touch

| Change | Code | Also |
|---|---|---|
| New tool | `Protocol/Tools/XTool.cs`, `ToolRegistry.cs`, `Schemas.cs`, `Protocol/Payloads/XPayload.cs` | `docs/tools.md`, tool table in the README, `docs/curl-testing.md` and `.html` |
| New field | payload, output schema in `Schemas.cs`, `Details` of the tool | `docs/tools.md`; the event JSON if snapshots carry it (old event files must still load) |
| Health rule or threshold | `Monitor/` (thresholds, assessor, hysteresis) | `docs/health.md`, the status table in the README; tests for the exact limit and for recovery |
| Environment variable | `Hosting/SysMonConfig.cs`, usage text in `Program.cs` | `docs/configuration.md`, `deploy/kairos-bundle/sysmon-mcp.env.example`; README only if most users need it |
| Hook setting | `Hooks/HookSettings.cs`, the allowed names in `Hooks/HookConfigFile.cs` | `docs/hooks.md` |
| Unit setting | `deploy/systemd/sysmon-mcp.service` **and** the copy in `deploy/kairos-bundle/90_sysmon-mcp.yaml` | `check.sh` compares them |

An invalid value of a setting must not fail silently: log a warning and use the default, or refuse to start, like the neighbouring settings.

## Before the PR

- Tests for the payload, the schema and both forms (compact and `detail`), and for missing and broken input.
- Call the tool on the published binary and look at the real output, for example with the `mcp` helper of `docs/curl-testing.md`.
- Compare the size before and after if the tool list or a default result grew, and put the figure into the PR.
- Compare the binary with the last release (`compatibility` skill): what is lost there is breaking.
- Then the `run-checks` skill.
