---
name: security-audit
description: Review sysmon-mcp for security problems, as a whole or for one change. Use when asked for a security review of the repo, a tag or a PR, and for changes to the HTTP server, hooks, child processes, journal parsing, tokens, the systemd unit or CI.
---

# Security audit

Read [docs/security.md](../../../docs/security.md) first: it is the promise to check. A statement there that the code does not keep is a finding.

## Who attacks

1. **A project the agent opens:** files in the working directory, environment variables from `.claude/settings.json`.
2. **Another local user:** can connect to the port, listen on it while the service is down, and choose process and container names.
3. **A web page in a browser on the machine:** cross-origin requests, DNS rebinding.
4. **Text that reaches the agent:** names and log lines can carry instructions.
5. **The supply chain:** actions, base images, packages, tags.

An agent user in the `docker` group is root-equivalent. The hooks guard against mistakes, not against such an agent; do not report that again.

## What must hold

| Area | Invariant |
|---|---|
| Child processes | Absolute path from fixed system directories, working directory `/`, no shell, no `SYSMON_TOKEN` in the environment, a timeout. .NET looks for a bare name in the current directory before `PATH` |
| Hooks | With `--config` only the root-owned file counts, never the environment. Without it only loopback or a Unix socket. The owner of a loopback listener is checked. Always exit 0; every failure lets the command through |
| Names and log text | Cleaned of control and bidi characters, quoted, cut in length. A name cannot forge another field, kill or line; test commas, quotes, line breaks, `sending ` and `Killed process ` inside a name |
| Command lines | Never read, never returned. earlyoom 1.8 and later logs them, so they are cut |
| HTTP | `Host` and `Origin` checked, token compared in constant time, limits on header, body, connections and subscribers, a timeout on every read. A slow client cannot keep the hooks out |
| Files | Event file 0600 in a 0700 directory, state files checked for their owner, the socket mode set before `listen` |
| Unit | Dynamic unprivileged user, no capabilities; the Kairos copy is the same |
| CI | Actions pinned by commit, base images by digest, least permissions per job, no untrusted `${{ }}` inside `run:` |

## How

1. Fix the state: a tag or commit, not a moving branch.
2. Find the places: `git grep -nE 'Process|File\.|Environment|LibraryImport|Socket|Regex' -- src`.
3. **Prove a finding** with the published binary, harmless marker files, dummy tokens and a private port. Add a control run that shows the
   opposite. A suspicion that could not be proven is reported as one.
4. Look for the same mistake in the other places.
5. Rate it by who can do it, under which conditions, and what they get.

Work only on this machine and with own processes. Do not test a service or account of somebody else.

## Report

Per finding: cause with file, what was tried, who is affected, the fix. Then what is in order, and what was only read or not looked at.
**Do not open public issues on your own:** ask the user whether to use a private advisory first. Fixes follow the `ship-change` skill, with the
reproduction as a test, and `docs/security.md` changes in the same PR.
