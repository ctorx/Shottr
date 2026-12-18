---
name: ship-it
description: Run the tests, bump the version, commit and push the work, then publish a GitHub release of Shottr.exe that installed copies pick up through self-update. Only the user starts this, by typing /ship-it.
argument-hint: "[patch|minor|major|<x.y.z>] [release notes]"
disable-model-invocation: true
---

# Ship it

Publish a Shottr release from the current working tree. The user typing
`/ship-it` is their approval to commit, push and publish. Stop at the first
failure and report it. Never skip, retry around or work around a failed step.

Installed copies of Shottr update themselves from the latest GitHub release.
The updater downloads the asset named `Shottr.exe` and refuses it unless its
hash matches the `SHA256SUMS` asset. Only `scripts\release.ps1` produces both
correctly, so always publish through that script and never with a hand-written
`gh release create`.

## Arguments

`$ARGUMENTS` may hold, in order:

1. **The version bump**, optional. `patch` is the default. `minor` and `major`
   bump those parts and reset the lower parts to zero. An explicit `x.y.z` sets
   that version, which must be higher than the current one.
2. **Release notes**, optional: any remaining text. When none are given, the
   release uses GitHub's generated notes.

## Steps

1. **Check the state.** Run `git status` and `git branch --show-current`. If
   nothing has changed since the last release tag (`git describe --tags --abbrev=0`)
   and the tree is clean, stop and say there is nothing to ship. Check that
   `gh auth status` succeeds. If it does not, stop and tell the user to run
   `gh auth login`.

2. **Run the tests.** Run `dotnet test Shottr.sln -c Release`. If the build or
   any test fails, stop and show the failing output. Commit nothing.

3. **Bump the version.** The only place the version is stored is the
   `<Version>` element in `src\Shottr\Shottr.csproj`, in MAJOR.MINOR.PATCH form.
   Edit it there and nowhere else. Check that the tag `v<new version>` does not
   already exist locally (`git tag -l v<new version>`) or on origin
   (`git ls-remote --tags origin v<new version>`).

4. **Commit.** Review the diff, then stage the changed files by name. Never
   stage secrets, local settings such as `.claude/settings.local.json`, or the
   `bin\`, `obj\` and `publish\` folders. Write the message in the repository's
   style, which is one plain sentence describing the change (see
   `git log --oneline -10`). When the work and the version bump are separate
   concerns, make two commits: the work first, then `Release <version>`. End
   each message with the attribution lines the session's instructions give.

5. **Push.** Run `git push origin <branch>`. If the push is rejected, stop and
   report it. Never force-push. The release script refuses to run while the
   branch has commits that are not on origin, so this push must succeed first.

6. **Release.** Run `.\scripts\release.ps1` in PowerShell, adding
   `-Notes "<notes>"` when notes were given. The script checks the tree is clean
   and pushed, builds, runs the tests, publishes the self-contained
   `publish\Shottr.exe`, checks the exe reports the new version, writes
   `publish\SHA256SUMS`, and then creates the tag and the release together in
   one `gh release create` command. If the script fails, read its last lines:
   it reports whether a tag or a release was left on GitHub. Pass that on to
   the user exactly. Do not delete tags or releases to clean up without asking.

7. **Verify.** Run
   `gh release view v<version> --json url,isDraft,isPrerelease,assets`. Confirm
   the release is neither a draft nor a prerelease, because the updater only
   sees the latest full release. Confirm the assets include both `Shottr.exe`
   and `SHA256SUMS`. Report anything missing as a failure.

8. **Report.** Give the new version, the commit(s) pushed, and the release URL.
