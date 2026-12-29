---
name: run-checks
description: Build and test sysmon-mcp the way CI does, and investigate red CI or flaky tests. Use before a push or PR, after a change to code, hooks, Dockerfile or the Kairos bundle, and when a test fails only sometimes.
---

# Run the checks

Needs exactly the SDK version of `global.json` (how to get it: `docs/development.md`), `clang`, `zlib1g-dev`, `curl`, `jq`; `socat` for the sd_notify checks and `yq` (mikefarah, current) for
the bundle. From the repository root, for the architecture of the machine (`linux-x64` or `linux-arm64`):

```bash
dotnet build -c Release
dotnet test -c Release --no-build
dotnet publish src/SysMon/SysMon.csproj -c Release -r linux-x64 -o out/
bash tests/integration.sh out/sysmon-mcp
bash tests/glibc.sh out/sysmon-mcp
bash deploy/kairos-bundle/check.sh
```

| Changed | Run |
|---|---|
| Only Markdown | links and anchors of the changed pages |
| `src/` or `tests/` | everything but the last line |
| `deploy/` | everything |
| `Dockerfile`, bundle image | also `docker build -t sysmon-mcp:ci .`; CI smoke-tests both images |

- Warnings are errors, also in the tests (for example CA1861).
- JSON is written and read without reflection, because of Native AOT. A new trim or AOT warning in the publish step is a failure.
- The integration test needs the AOT binary: a JIT build fails the memory budget (40 MiB).
- If the number of integration checks changes, correct it in `docs/development.md`.
- Changed the hooks: `bash tests/hook-load.sh` runs them against a running service and needs no memory. It fails when nothing was `critical`, so
  use a private server with `SYSMON_THRESHOLDS=ram_warn=100,ram_crit=99.99` and set `SYSMON_URL` and `SYSMON_BIN`.
- Never run `tests/pressure.sh` here. It fills the memory until something is killed: only on the test VM, and only when the user asks.

Report the numbers (tests passed, checks passed) and name what was skipped.

## Red CI

`gh pr checks <n>`, then `gh run view <run-id> --log-failed`. Find the first real error. Do not re-run a job in the hope that it turns
green, except for a clear outage (runner, registry, Sigstore).

## A flaky test

1. Read the failure and explain the order of events that leads to it. A longer timeout without that explanation is not a fix.
2. Decide whether the test or the product has the race. If it is the product, that is a bug with its own issue.
3. Wait for a state, not for time: a counter, a log line (`WaitForLogAsync`), an event, or `ManualTimeProvider`.
4. Prove it: run the test class 30 times while every core is busy, then the full suite twice.
