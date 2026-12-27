---
name: update-sdk
description: Update the pinned .NET SDK of sysmon-mcp and its base images. Use for the monthly .NET servicing release, a .NET CVE, a Dependabot pull request for dotnet, an "SDK not found" error, or when considering a new feature band or .NET version. Covers where to change it, what to test and whether a release is needed.
---

# Update the .NET SDK

The strategy is in [docs/development.md](../../../docs/development.md#sdk-version). The one fact that explains it: **Native AOT compiles the
.NET runtime into the binary.** A runtime fix reaches users only through a new SDK *and* a new sysmon-mcp release. Updating .NET on their
machine or pulling a newer base image does not help them.

## 1. Where are we?

```bash
bash .claude/skills/update-sdk/scripts/sdk-status.sh
```

It shows the pinned SDK and its runtime, whether all pins agree, and the newer releases with their CVEs. Decide what kind of update it is:

| Kind | Example | How |
|---|---|---|
| Patch in the same band | 10.0.405 to 10.0.406 | Routine, one PR, within a week of the release; at once if a CVE affects the product |
| New feature band | 10.0.4xx to 10.0.5xx | Own issue; expect new analyzer warnings; `--new-band` |
| New .NET version | 10 to 11 | Own project with an issue, never by Dependabot. Stay on LTS versions unless the user decides otherwise, and move before the support of the current one ends |

Read the CVEs of the skipped releases and sort them: **runtime** (sockets, JSON, regex, text encoding, crypto, GC: does this server use the
part?), **SDK only** (NuGet, MSBuild: the build is exposed, the users are not), **not ours** (ASP.NET Core, WPF, Windows). Put the result into the PR.

## 2. Change it

```bash
bash .claude/skills/update-sdk/scripts/bump-sdk.sh 10.0.406
```

All places, if it has to be done by hand:

| File | What |
|---|---|
| `global.json` | `sdk.version`; `rollForward` stays `disable` |
| `Dockerfile`, build stage | `dotnet/sdk:<sdk>-noble-aot@sha256:…` |
| `deploy/kairos-bundle/Dockerfile` | the same line; both build stages stay identical |
| `Dockerfile`, final stage | `dotnet/runtime-deps:<runtime>-noble-chiseled@sha256:…`; the **runtime** version, not the SDK version |
| `.github/dependabot.yml` | only for a new feature band: `versions: [">=…"]`, twice, is the first SDK of the band after the pinned one |
| `src/SysMon/packages.lock.json`, `src/SysMon/PackageDownloads.targets` | `scripts/update-locks.sh`; never by hand, except for a new line when the SDK downloads another package |

CI takes the version from `global.json`. README and docs name no SDK version, so nothing to change there. Take the digest of the multi-arch
index, not of one architecture.

**A Dependabot PR (group `dotnet`) is always red at first:** it changes `global.json` and the Dockerfiles, but not the lock file and the hashes
(NU1004, or "not pinned in PackageDownloads.targets"). Check that all three files are changed, then run `update-locks.sh` on its branch and commit
the result, or make an own PR with `bump-sdk.sh`. A red image job with "A compatible .NET SDK was not found" means that one of the three is missing. An image change with the *same* version is a rebuilt base (Ubuntu
fixes): only the image jobs matter.

### Lock files and hashes

What they cover is in [docs/development.md](../../../docs/development.md#packages). When a build complains:

| Message | Meaning | Do |
|---|---|---|
| NU1004 after an SDK or package change | the lock file was not updated | `update-locks.sh`; for a test package `dotnet restore` is enough |
| NU1004, "runtime identifiers have changed" | `dotnet restore -r` | restore without `-r` |
| "not pinned", new version | the SDK changed | `update-locks.sh` |
| "not pinned", new package name | the SDK downloads one more | find out what it is, add a line `ID\|0\|0`, run `update-locks.sh` |
| NU1403, or "not pinned" with the **same** version | the content is not what was reviewed | **Stop.** Do not update the hash. Clear the package cache (`dotnet nuget locals all --clear`, or the Actions cache) and try again; if it stays, compare with nuget.org and tell the user |

In the diff of an SDK update, the lock file of the server changes only the versions and hashes of the compiler packages. Anything else needs an explanation.

## 3. Test

Install the new SDK first (docs/development.md). Then:

| Check | Patch | Band | New .NET |
|---|---|---|---|
| `run-checks` skill: build without warnings, unit tests, AOT publish, integration | yes | yes | yes |
| CI on x64 **and** arm64, both images, version and commit in `--version` | yes | yes | yes |
| `scripts/compare-binaries.sh OLD NEW` with the binary of the last release | yes | yes | yes |
| Sandbox start: the systemd unit on a VM (`systemctl start`, `health`, a hook) | if the runtime changed syscalls or crashes at start | yes | yes |
| `live-client-test` skill at forced `warn` and `critical` | no | one client | all clients |
| Kairos bundle on a node, including a reboot | no | yes | yes |
| `tests/pressure.sh` on the test VM, if the user agrees | no | no | yes |

What an SDK update can break here, so look at it on purpose:

- **Memory:** the effect of `System.GC.Gen0MaxBudget` in the csproj was measured, not promised by .NET. The "GC budget" part of the integration test guards it;
  compare the peak too.
- **Trimming and AOT:** new IL warnings. Fix the cause, do not suppress them.
- **Analyzers** (`AnalysisLevel` is `latest-recommended`): new rules stop the build. Fix them in the same PR if they are few, otherwise first in
  an own one.
- **Behaviour under our feet:** socket options (`SO_REUSEADDR`), process start and `PATH` lookup, `File` modes, JSON escaping. Tests
  cover them; read a failure as a change of .NET, not as a flaky test.
- **Unit hardening:** a runtime that needs a new syscall or writable memory fails only under `SystemCallFilter` and `MemoryDenyWriteExecute`,
  not in CI.

`compare-binaries.sh` prints the runtime that is inside each binary: the new one must show the new runtime. Differences of a few percent in size
and RSS are normal; more than 10 % needs an explanation. The hook time varies, so swap the order and run it again before believing it.

## 4. Pull request and release

- Branch `chore/sdk-X.Y.ZNN`, title "Update the .NET SDK to X.Y.ZNN", nothing else in it.
- Text: old and new SDK and runtime, the CVEs that matter, the comparison, what was not tested.
- **Runtime CVE that affects the server or the hook:** a patch release right after the merge (`cut-release` skill). Its notes say that updating
  .NET on the machine is not enough.
- SDK-only or unrelated CVEs: no release of its own; the fix goes out with the next one.
- Problem after the merge? Revert the PR. All pins go back together, which is why they are changed together. Then open an issue.
