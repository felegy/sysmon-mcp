---
name: live-client-test
description: Test sysmon-mcp with the real Claude Code, Copilot CLI or Codex CLI. Use to check hooks at forced warn or critical, to see what a client really sends to the model (tools, schemas, tokens), after a client update, or before a release that changes hooks.
---

# Test with real clients

Results go into `docs/clients.md`, with date, client version and sysmon version. Earlier results stay as history.

## Safety

- Use a private server on its own port. Never change the installed service, `/etc/claude-code`, `/etc/github-copilot` or the user's client
  settings without asking.
- Real memory pressure (`tests/pressure.sh`) only on the test VM and only when the user asks; `--dry-run` first. With `--hooks` it also checks the hooks;
  do this for a release that changes them.
- No real token in a file that is kept. Save request bodies, not headers.

## Force a state

No memory has to be filled: the thresholds decide.

```bash
SYSMON_LISTEN=tcp://127.0.0.1:18765 SYSMON_THRESHOLDS=ram_warn=99.9,ram_crit=1 sysmon-mcp --http      # warn
SYSMON_LISTEN=tcp://127.0.0.1:18765 SYSMON_THRESHOLDS=ram_warn=99.9,ram_crit=99.8 sysmon-mcp --http   # critical
```

Check the hook alone first:

```bash
echo '{"session_id":"t1","tool_name":"Bash","tool_input":{"command":"docker run --rm hello-world"}}' \
  | SYSMON_LISTEN=tcp://127.0.0.1:18765 sysmon-mcp --hook claude pre-tool-use
```

The hooks that are installed for the machine ignore the environment (`--config`), so they keep talking to the real service. For a live
session give the client its own hook without `--config`, in an empty `HOME`, `COPILOT_HOME` or `CODEX_HOME`.

## Expected in a live session

| Step | Result |
|---|---|
| `ok` | nothing |
| First shell command at `warn` | context text |
| Next command, nothing changed | silent |
| A new kind of problem, still `warn` | context text once |
| Shell command in a subagent | context text once, in its own context |
| Heavy command at `critical` | refused with the reason |
| `docker ps` or `docker stop` at `critical` | runs, with the context text |
| Service stopped | nothing, the command runs |

Also try it inside the sandbox the agents really use (bubblewrap): user ids and a read-only runtime directory look different there.

## What reaches the model

A local stand-in for the model API records the requests, so no account and no tokens are used. For Claude Code:

```bash
node .claude/skills/live-client-test/scripts/model-stub.js /tmp/stub 8899 '{"name":"Bash","input":{"command":"echo hi","description":"x"}}' &
env -i PATH="$PATH" HOME="$(mktemp -d)" ANTHROPIC_API_KEY=dummy ANTHROPIC_BASE_URL=http://127.0.0.1:8899 \
  CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1 claude -p hello --mcp-config mcp.json --strict-mcp-config --allowedTools Bash </dev/null
jq '.tools[] | select(.name | startswith("mcp__sysmon"))' /tmp/stub/req*.json
```

The optional third argument is a tool call that the stub makes the client run once. Hook texts are in the messages of the next request.
For Copilot CLI and Codex CLI `docs/clients.md` names the settings for a local endpoint; the stub speaks only the Anthropic API.

Token figures from another tokenizer are estimates: name the tokenizer.
