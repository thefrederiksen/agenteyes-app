APPROVE

No findings. Two observations below, neither of which proves harm in this change; both are worth an
issue of their own and neither blocks the merge.

## What was asked, and the answer to each question

- **Does the guard fail CLOSED on every path?** Yes, for the four named cases.
  - *A link loop.* The operating system cannot resolve it, so `Directory.Exists(full)` is false and
    `Resolve` returns the textual full path before the walk begins. That path names no folder, so no
    existing capture folder can equal it and nothing is deleted; a looping CAPTURE folder is turned
    away earlier still by the housekeeper's own `Directory.Exists` check ("does not exist yet").
    The walker's ceiling is tested directly on `FollowEveryLink`, which is why it is `internal`.
  - *The 64-link ceiling.* `followed` counts every link across every restart; past 64 the walker
    returns null with an error naming the limit and the last link. `Resolve` returns that null and
    `CleanCaptures` turns it into `protectedError`, which makes EVERY capture folder refuse. Linux
    stops a lookup at 40 links in total and macOS at 32, so no path the OS resolves can reach 64.
  - *An unreadable link.* `ResolveLinkTarget` throws for any error other than "not a link"; the
    non-Windows branch wraps the walk in try/catch and returns null with the message. Closed.
  - *A path that does not exist.* The textual full path stands for it, as before this PR and as on
    Windows. A folder that does not exist has nothing to delete.
- **Does `..` after a link resolve the way the OS does?** Not through `Resolve`, and the PR body
  overstates this - see observation 1. It does not open the guard in any realistic configuration and
  it is unchanged from `main`.
- **Is the Windows branch truly unchanged?** Functionally yes. The `#if WINDOWS` region gains three
  `Log` calls and splits one `return` into an assignment and a `return`; `GetFinalPathNameByHandle`,
  the share flags, the `\\?\` and `\\?\UNC\` stripping and the trailing-separator trim are byte for
  byte what `main` has. The shared prefix gains two `Log.Info` calls. `Log.Write` swallows its own
  exceptions ("Logging must never throw"), so no new throw path reaches the Windows branch, which has
  no try/catch of its own.
- **Do the tests prove protection rather than pass on an inert housekeeper?** Yes. The two
  protection tests (`Run_AProtectedFolderReachedThroughASymlinkedAncestor_...` and its mirror image
  with the link on the protected side) share one fixture with
  `Run_TheSameFolderNotOnTheProtectedList_DeletesTheEightDayCapture`, which runs the same pass with
  the protected list empty and asserts the capture is GONE and `BytesReclaimed == 1000`. An inert
  pass fails that test. The fixture is two links deep (`alias -> via/Screenshots`, `via -> real`),
  which is exactly the shape one pass of substitution could not resolve, and
  `Resolve_AResolvedIdentity_LeadsThroughNoSymbolicLinkItself` asserts the property the fix is
  about rather than its consequence. `evidence/02-mac-tests-before-the-fix.txt` shows seven of the
  eleven new tests red on `main`'s `FolderIdentity.cs`, with the three that stay green each
  explained (two premise tests and the paired deleting test).
- **Is every file ASCII, and does the evidence name no private data?** Yes to both, measured. All
  16 changed files were scanned byte by byte: 110,282 bytes, 0 bytes above 0x7F. The evidence shows
  home paths only as `/Users/<user>`, `scripts/check-proof-identity.py` reports `[OK]` over 1,798
  files, and a search for the owner's name, email shapes, machine names and LAN addresses in the
  proof folder found nothing.

## Observations (not findings)

1. **The `..` handling in `FollowEveryLink` is not reachable from `Resolve`, and the PR body's
   sentence "a `..` component resolves against the already-resolved path ... which is what POSIX
   means by it" is true of the walker but not of the product.** `Resolve` runs `Path.GetFullPath`
   first, which collapses `..` textually before the walk sees the path, and a link TARGET spelt with
   `..` is collapsed textually by `DirectoryInfo.FullName` before it is re-walked. So a target such
   as `/var/../x` on a Mac is walked as `/x` where the OS would reach `/private/x`. This is the same
   textual collapse `main` already performed, it needs a hand-made link whose target is spelt with
   `..` after another link, and on the capture side .NET's own enumeration and delete go through the
   same `GetFullPath`, so the folder the identity describes is the folder the pass touches. Not harm
   in this change; worth an issue so the documented contract matches the code.
2. The `!Path.IsPathRooted(targetPath)` branch cannot fire: `ResolveLinkTarget` returns a
   `FileSystemInfo` whose `FullName` is always rooted. Dead but harmless; a stated error beats a
   silent one if .NET ever changes that.

## Scope - what I read

- `gh issue view 244`, `gh pr view 246`, `gh pr diff 246`, and finding F4 in PR #242's body.
- `src/AgentEyes.Core/Housekeeping/FolderIdentity.cs` in full, plus its diff against `origin/main`.
- Every caller: `Housekeeper.CleanCaptures` (the protected-identity list, `protectedError`, the
  per-folder refuse-and-report path), `HousekeepingCapturePlan.SameFolder` and `For`, and
  `Config.cs`'s use of `SameFolder`.
- `tests/Shared/FolderIdentitySymlinkTests.cs`, `tests/AgentEyes.Tests.Mac/MacFolderIdentityTests.cs`,
  `tests/AgentEyes.Tests.Mac/MacOnlyFactAttribute.cs` beside the Linux suite's
  `LinuxOnlyFactAttribute.cs`, both test csproj changes, and the Windows junction test
  `StorageSettingsTests.FolderIdentity_JunctionAndTarget_AreTheSameFolder`.
- `src/AgentEyes.Core/Log.cs` (to confirm logging cannot throw) and `AgentEyes.Core.csproj`'s
  platform split.
- `docs/cencon/proof/issue-244/README.md` and all nine files under `evidence/`.

## Ran (Windows, this worktree at `4be8725`)

- `dotnet build AgentEyes.sln -c Release`: `0 Error(s)` (25 warnings, all in unchanged files).
- `dotnet test tests/AgentEyes.Tests -c Release -p:Platform=x64 --no-build --filter
  "FullyQualifiedName~Housekeep|FullyQualifiedName~StorageSettings|FullyQualifiedName~FolderIdentity|FullyQualifiedName~CaptureService"`:
  Passed 169, Failed 0, Skipped 0. That includes the Windows junction test, so the Windows branch is
  exercised, not only compiled.
- Byte scan of all 16 changed files for non-ASCII (0 found); `python -I scripts/check-proof-identity.py`
  (`[OK]`, 1,798 files); a grep of the proof folder for private names, email shapes, machine names
  and LAN addresses (no hits).
- `gh pr checks 246`: 8 of 8 green at `4be8725` (push and pull_request runs, each with
  evidence-identity, linux, macos, windows). `mergeStateStatus` CLEAN.

## Could not reach

- No macOS or Linux here. The Mac and Linux test projects do not build on Windows (NU1201), so the
  eleven new tests were NOT executed on this machine. I rely on CI at `4be8725`: linux 500/0/2 of 502
  (501/1/502 with the ffmpeg opt-in), macos 457/0/1 of 458, both including the new tests (the Linux
  count is 8 above `main`'s 494, the macOS count 11 above `main`'s 447).
- The `run-mac-proof.sh` harness (80/80) was not re-run; `evidence/06-mac-proof-harness.txt` is the
  PR author's run.
- The full Windows suite was not run here by instruction (it drives the owner's webcam); CI's
  windows job ran it: 2681/0/16 of 2697 plus DesktopApp 23/23.
