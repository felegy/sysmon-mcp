---
name: ship-change
description: Take a change in sysmon-mcp from finding to pull request. Use for fixing a bug or an issue, adding a feature, filing issues for findings, or applying review comments. Covers issue text, branch, tests, documentation and PR text.
---

# Ship a change

Order: issue, branch, reproduction, fix with test, documentation, checks, pull request. Creating issues, pushing and opening a PR are
public: do them when the user asked for them, otherwise prepare them and ask.

## 1. Issue

- Search first: `gh issue list --state all --search "<words>"`.
- One problem per issue. Sections: **Problem** (what happens, since which version, measured numbers), **Steps to reproduce** if there are
  any, **Proposal**. Separate what was measured from what is assumed.
- Label `bug`, `enhancement` or `documentation`.
- A vulnerability is not a public issue unless the user decides so: [SECURITY.md](../../../SECURITY.md).

## 2. Branch and fix

- Branch from a fresh `origin/main`: `fix/…`, `feat/…`, `docs/…`, `test/…`, `ci/…` or `chore/version-X.Y.Z`.
- Reproduce the problem before changing anything, and keep the command. For a parser, use real input as a fixture in
  `tests/SysMon.Tests/fixtures/`.
- Add a test that fails without the fix. Test names are sentences: `A_second_server_cannot_share_the_port`.
- Tools, fields, settings or hook output change? Follow the `mcp-surface` skill too.
- Comments give the reason, not what the line does.

## 3. Documentation

Change it in the same PR. The README is the short user guide; details belong into `docs/`:

| Changed | Page |
|---|---|
| Setting, command line, exit code, log | `docs/configuration.md` |
| Tool, field, event history | `docs/tools.md` |
| Rule or threshold | `docs/health.md` |
| Hook | `docs/hooks.md` |
| Unit, container image, Kairos | `docs/deployment.md`, `deploy/kairos-bundle/README.md` |
| Limit, trust boundary | `docs/security.md` |
| What users can rely on | `docs/compatibility.md` |
| MCP behaviour | `docs/protocol.md` |
| Measured client behaviour | `docs/clients.md` |
| Tests, layout, release process | `docs/development.md` |

`docs/curl-testing.html` is a hand-kept copy of `docs/curl-testing.md`: change both. Write plain English in short sentences, and do not
state a number that was not measured.

## 4. Checks and pull request

- Run the `run-checks` skill.
- Commit subject and PR title: an imperative sentence of what changes for the user, without a prefix ("Validate the Host header
  against DNS rebinding").
- PR text: what changes and why, `Closes #N` for each issue, **Breaking** with the needed action if there is any, **Checked** with
  numbers, and what was *not* checked.
- Do not change the version in the PR; that is the `cut-release` skill.
- After the push, wait for CI and read the log of a red job before changing anything.

## Review comments

Reproduce each finding first. Fix the real ones on the same branch with a test, and say why the others are left. If a finding shows a
wider problem, look for the same mistake elsewhere.
