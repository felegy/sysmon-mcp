---
name: cut-release
description: Release sysmon-mcp. Use for bumping the version, choosing the next version number, writing release notes, or verifying a published release (tarballs, checksums, images).
---

# Cut a release

Pushing the `vX.Y.Z` tag publishes binaries and images at once. **Create and push a tag, or edit a published release, only when the user
asks for exactly that.** Everything before it can be prepared.

## 0. SDK

Run `bash .claude/skills/update-sdk/scripts/sdk-status.sh`. The runtime is inside the binary, so a release with an old SDK ships its
security holes. If an update is available, tell the user and suggest the `update-sdk` skill first.

## 1. Version number

Look at `git log --oneline "$(git describe --tags --abbrev=0 origin/main)"..origin/main`, and compare a build of `main` with the last release
(`compatibility` skill). What raises which number is in [docs/compatibility.md](../../../docs/compatibility.md#version-numbers).

## 2. Version PR

On a branch `chore/version-X.Y.Z` from a fresh `origin/main`:

```bash
bash .claude/skills/cut-release/scripts/bump-version.sh X.Y.Z
```

It changes the csproj and the pinned versions in the README, `docs/deployment.md` and the bundle README, and prints the diff. Mentions of
older versions that are history (measurements, upgrade notes) stay. The PR is titled "Bump the version to X.Y.Z", holds nothing else,
and names the PRs that the release contains.

## 3. Tag

After the merge, with green CI on `main`. The tag is annotated, sits on the commit of the version PR and must match the csproj, or CI
fails:

```bash
git fetch origin && git tag -a vX.Y.Z -m "vX.Y.Z" <commit> && git push origin vX.Y.Z
```

## 4. Release notes

CI creates the release with generated notes. Put the hand-written part above "What's Changed" (`gh release edit vX.Y.Z --notes-file …`):

1. One or two sentences: what kind of release it is, who should update, and in bold if an action is needed.
2. **Upgrade notes:** breaking changes first, each with what to do; the order of steps if it matters (binary before hook files); Kairos.
   Coming from an older version? Link the notes that apply too.
3. The issues by number, each with what was wrong for the user.
4. **Tested**, and what was not tested.
5. The install commands with this version.

Take every statement from the merged PRs, not from memory. Links to documentation point to the tag, not to `main`.

## 5. Verify

```bash
bash .claude/skills/cut-release/scripts/verify-release.sh X.Y.Z
```

It checks the published files of this machine's architecture and runs the integration test of the tag against the binary. Then check that the
release is not a draft and that the issues it names are closed, and report what was not covered (the other architecture, the images, a
Kairos boot).
