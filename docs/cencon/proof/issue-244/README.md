# Issue #244 - a protected folder reached through a symlink is still protected

The capture cleanup from #235 is forbidden to delete inside a protected folder (the OS Screenshots
folder, which other tools share). On macOS and Linux that guard could fail OPEN, and PR #242's macOS
verification measured it (finding F4, `evidence/06b-probe-folder-identity.txt`): a capture INSIDE the
protected folder was deleted.

Everything here was taken on a Mac (macOS 26.5.2 arm64, .NET SDK 10.0.403 building net8.0), on branch
`issue-244-folder-identity-symlinks` cut from `origin/main` at `611284b`. `evidence/00-machine.txt`
is the machine. The evidence files are verbatim tool output, with ONE edit, named where it is: xunit
marks a truncated string in an assertion message with three U+00B7 MIDDLE DOT characters, and those
six non-ASCII bytes in `evidence/02-mac-tests-before-the-fix.txt` were replaced by ASCII full stops
for the repo's ASCII-only rule. The file says so at its head. No other file in this change holds a
non-ASCII byte.

---

## The root cause, and what was changed

`FolderIdentity.Resolve`'s non-Windows branch walked the path one component at a time and, whenever a
component was a symbolic link, replaced the path so far with that link's target - and then carried on
from there without ever re-walking the target. `Path.GetFullPath` does not resolve links, so anything
symbolic inside the target survived into the answer.

That is enough to give ONE folder TWO identities, and on a Mac it needs no unusual setup at all,
because `/var -> private/var` and `/tmp -> private/tmp` exist on every Mac and `$TMPDIR` lives under
`/var`:

* the folder reached directly, `/var/folders/.../SharedShots`, resolved to
  `/private/var/folders/.../SharedShots` - the `/var` ancestor WAS substituted, because the walk
  reached it as a component;
* a symbolic link to that same folder resolved to `/var/folders/.../SharedShots` - the link's target
  string begins `/var`, it was substituted in one step, and the `/var` in it was never looked at.

`HousekeepingCapturePlan.SameFolder` then compared those two strings, found them different, and the
housekeeper cleaned the folder it exists to protect. This is also why a run based under
`/private/tmp` passed all 80 of #242's checks while the same run under the default `$TMPDIR` failed
four: a canonical base hides the defect entirely.

The fix is in `src/AgentEyes.Core/Housekeeping/FolderIdentity.cs` and is one idea: **every
substitution restarts the walk.** The link's target is walked again from the root, carrying whatever
part of the original path had not been reached yet, so the answer is link-free however deep the
links nest. A `..` component is resolved against the already-resolved path rather than collapsed
textually, which is what POSIX means by it. Each link followed costs one of `MaxLinksFollowed` (64);
past that, `Resolve` returns null with an error naming the limit and the last link, which makes the
caller refuse the folder - the protected-folder check fails CLOSED, as it already does for any folder
whose identity cannot be established. 64 is above the operating system's own ceiling (MAXSYMLINKS,
32), so no path that really exists can reach it.

No fallback was added and nothing else changed. The Windows branch still asks
`GetFinalPathNameByHandle` for the final path and is untouched apart from the logging below.

| File | Change |
|---|---|
| `src/AgentEyes.Core/Housekeeping/FolderIdentity.cs` | the restart-the-walk resolution, the link ceiling, and entry/exit/error logging on `Resolve` |
| `tests/Shared/FolderIdentitySymlinkTests.cs` | NEW - 8 tests, compiled into the macOS AND Linux suites |
| `tests/AgentEyes.Tests.Mac/MacFolderIdentityTests.cs` | NEW - 3 tests on the two symlinks every Mac has |
| `tests/AgentEyes.Tests.Mac/MacOnlyFactAttribute.cs` | NEW - the sibling of the Linux suite's `LinuxOnlyFactAttribute` |
| `tests/AgentEyes.Tests.Mac/AgentEyes.Tests.Mac.csproj`, `tests/AgentEyes.Tests.Linux/AgentEyes.Tests.Linux.csproj` | link the shared test file in |

`Resolve` had no logging at all; it now logs entry, exit and every error, as the coding standard
requires. The visible consequence: on a host that has capture folders configured, a housekeeping pass
writes about six more log lines than before. On macOS today it writes none, because nothing fills
`CaptureFolders` or `ProtectedCaptureFolders` there yet.

The new tests are in `tests/Shared/` because `FolderIdentity` has ONE non-Windows branch and both
platforms run it. They are deliberately NOT linked into the Windows suite: creating a symbolic link
on Windows needs Developer Mode or elevation, and Windows resolves its own aliases through a
different code path that already has its own junction test
(`StorageSettingsTests.FolderIdentity_JunctionAndTarget_AreTheSameFolder`).

---

## Expected vs Actual, per acceptance criterion

### AC1 - on macOS, an 8-day `AgentEyes_*.png` inside a protected folder addressed through a symlinked ancestor is NOT deleted

**Expected:** the file survives a real (not report-only) housekeeping pass, the folder is reported
as skipped, and `run-mac-proof.sh` under the default `$TMPDIR` reports 80/80.

**Actual:** both.

The unit test is `FolderIdentitySymlinkTests.Run_AProtectedFolderReachedThroughASymlinkedAncestor_KeepsTheEightDayCapture`.
Its fixture is the defect's shape, two links deep so that one pass of substitution cannot resolve it:

    <temp>/real/Screenshots   the folder itself, holding one 8-day AgentEyes capture
    <temp>/via                a symbolic link to <temp>/real
    <temp>/alias              a symbolic link whose TARGET is <temp>/via/Screenshots

`Housekeeper.Run` is then given `CaptureFolders = { alias }` and `ProtectedCaptureFolders = { real/Screenshots }`
with the shipped ages. The capture is still there, `BytesReclaimed` is 0, and the folder carries a
skip reason. `Run_AProtectedFolderSpeltThroughTheSymlink_KeepsTheEightDayCapture` is the mirror image,
with the link on the protected side instead.

**The paired deleting test matters more than either of them.** A housekeeper that deleted nothing at
all would pass both. `Run_TheSameFolderNotOnTheProtectedList_DeletesTheEightDayCapture` runs the same
fixture with the protected list EMPTY and asserts the capture is gone and 1000 bytes were reclaimed -
so the fixture is provably one the pass would otherwise clean, and the two tests above are about the
protected-folder check rather than about an inert pass.

The harness: `docs/cencon/proof/issue-235/mac/run-mac-proof.sh` from PR #242's branch
(`origin/proof/issue-235-macos`), run with no argument so the scratch base is the default `$TMPDIR`
(`/var/folders/b8/.../T/`, under the `/var` symlink - `evidence/00-machine.txt`). It was copied into
this worktree at its own path, run, and removed again, so none of #242's files are in this change.

`evidence/06-mac-proof-harness.txt` is that run, taken after `origin/main` was merged into this
branch. Nothing is borrowed and nothing is applied by hand:

    the macOS gate       : Passed! - Failed: 0, Passed: 456, Skipped: 2, Total: 458
    the harness          : [harness] RESULT: all 80 check(s) PASS
    the script's verdict : [OK] the macOS gate and every harness check passed
    exit code            : 0

The 80 include the four checks that are finding F4:

    [OK]   M10 the 40-day capture in the protected folder survives
    [OK]   M10 the protected folder is unchanged
    [OK]   M10 the symlinked alias is refused as the protected folder
    [OK]   M10 the symlinked alias deleted nothing

**Before that merge the same run reported the identical 80/80 and exited 1 for exactly one reason:**
the macOS suite was red for issue #238 -
`MacForeignFfmpegOptionTests.NoForeignFfmpegOptionInAnyAvfoundationArgumentList`, "no fixture for
parameter 'mode' of type CameraMode". That was red on `main` already and had nothing to do with #244;
`run-mac-proof.sh` fails the whole script when the suite is not green, which is why its verdict line
read `[FAIL]` while all 80 of its own checks passed. PR #241 fixed it and is now merged (`e7ecdd9`),
so the run above is clean end to end and the hand-patched run that used to sit at
`evidence/07-mac-proof-harness-with-pr241.txt` is gone - it has nothing left to show.

`evidence/08-probe-folder-identity.txt` is the defect itself, measured before and after. Under
`$TMPDIR`, where #242 recorded `SameFolder(the two) : False`, both spellings now resolve to the
`/private/var` form and `SameFolder` is True.

### AC2 - on Linux, the same with an explicit symlinked ancestor

**Expected:** the same tests pass in `tests/AgentEyes.Tests.Linux`.

**Actual:** they pass - `evidence/04-linux-tests.txt`, `Passed! - Failed: 0, Passed: 499, Skipped: 3,
Total: 502`. The eight shared tests are in that count, and they are the reason it is 502 rather than
`main`'s 494.

The shared tests depend on no `/var`, no `/tmp` and no operating-system convention: the fixture
creates its own two symbolic links with `Directory.CreateSymbolicLink`, which is the "explicit
symlinked ancestor" the issue asks for. That run was on a Mac - but **GitHub Actions then ran the same
suite on a real Linux runner and it passed**: `Passed! - Failed: 0, Passed: 500, Skipped: 2,
Total: 502`, and `501/1/502` with the ffmpeg opt-in on. `evidence/09-ci-on-pr-246.txt`. AC2 is
satisfied on the platform, not only in substance.

### AC3 - the Mac and Linux test projects and the Windows test suite pass

**Expected:** all three green.

**Actual:** two of the three were run here, and the Windows suite was not.

| Gate | Result | Evidence |
|---|---|---|
| `dotnet build src/AgentEyes.Core -c Release` (macOS, net8.0) | `Build succeeded. 0 Error(s)` | `evidence/01-core-build-mac.txt` |
| `dotnet test tests/AgentEyes.Tests.Mac -c Release` | **Passed 456**, Failed 0, Skipped 2, Total 458 (in `evidence/03-mac-tests.txt`, taken before the merge: Failed 1, Passed 455 - the one failure being #238) | `evidence/03-mac-tests.txt`, `evidence/06-mac-proof-harness.txt` |
| `dotnet test tests/AgentEyes.Tests.Linux -c Release` | Passed 499, Failed 0, Skipped 3, Total 502 | `evidence/04-linux-tests.txt` |
| Core compiles for `net8.0-windows10.0.19041.0` | `Build succeeded. 0 Error(s)` | `evidence/05-core-windows-target-build.txt` |
| `scripts/check-proof-identity.py` (issue #173) | `[OK]` - 1797 files scanned | run in this worktree |

And the four CI gates on PR #246 at head `2e651f0`, which is where the Windows suite actually got run
and where a real Linux kernel ran the Linux one (`evidence/09-ci-on-pr-246.txt`; runs 46198734032 and
46198738020, both `success`):

| CI job | Result |
|---|---|
| `linux` | **PASS** on a real Linux runner - 500 passed, 0 failed, 2 skipped, 502 total; 501/1/502 with `AGENTEYES_FFMPEG_TESTS=1` |
| `macos` | **PASS** - 457 passed, 0 failed, 1 skipped, 458 total |
| `windows` | **PASS** - `AgentEyes.sln` built, `AgentEyes.Tests` 2681 passed / 16 skipped / 2697 total, `AgentEyes.Tests.DesktopApp` 23/23; 2700/1/2701 with the ffmpeg opt-in |
| `evidence-identity` | **PASS** |

Two failures were seen on the way to that, and `evidence/09-ci-on-pr-246.txt` records both rather than
leaving a green badge to speak for itself. Before the merge, at `b923e3a`, the `macos` job failed on
the one #238 test. At this head the push run's `windows` job first failed on
`MicChainStallTests.RunStage_OutputStopsAdvancing_IsFailedByTheWatchdog` - "took 39.5s - not the 5 s
bound", a wall-clock bound on a shared runner. What makes that a flake rather than a regression is
not an opinion: the SAME commit passed the `windows` job in the pull_request run while the push run
was failing, and passed again on the rerun. Nothing in this change touches the microphone chain or
its watchdog. No issue tracks that particular flake yet; #174 tracks a different intermittent one.

`main` at `611284b` had a macOS suite of 447 tests - 444 passed, 1 failed for #238, 2 opt-in skips
(445 passed with PR #241, which is now merged). This branch's is 458,
the eleven new tests being the difference. The Linux suite goes from 494 to 502, the eight shared
tests being the difference. The skips in each are the pre-existing ffmpeg and process opt-ins, not
anything of mine.

### The red-before run - the tests fail on `main`'s code

A regression test that would pass either way proves nothing. `evidence/02-mac-tests-before-the-fix.txt`
is the macOS suite with both new test files in place and `FolderIdentity.cs` taken from `origin/main`
(the one test of the new link ceiling was removed for that run, because `main` has no
`FollowEveryLink` for it to call and the suite would not compile; both files were restored
immediately). SEVEN of the new tests fail there:

    MacFolderIdentityTests.Resolve_ALinkWhoseTargetIsSpeltThroughTheVarSymlink_HasTheFoldersIdentity
    FolderIdentitySymlinkTests.Resolve_ALinkWhoseTargetHasASymlinkedAncestor_HasTheSameIdentityAsTheFolder
    FolderIdentitySymlinkTests.Resolve_APathUnderASymlinkedAncestor_HasTheSameIdentityAsTheFolder
    FolderIdentitySymlinkTests.Resolve_AResolvedIdentity_LeadsThroughNoSymbolicLinkItself
    FolderIdentitySymlinkTests.Resolve_ATrailingSeparatorAndADotSegment_DoNotChangeTheIdentity
    FolderIdentitySymlinkTests.Run_AProtectedFolderReachedThroughASymlinkedAncestor_KeepsTheEightDayCapture
    FolderIdentitySymlinkTests.Run_AProtectedFolderSpeltThroughTheSymlink_KeepsTheEightDayCapture

The eighth failure in that file is #238. THREE of the new tests pass on `main`, and each is meant to.
`Resolve_SlashTmp_IsSlashPrivateTmp` and `Resolve_TheSameFolderUnderVarAndUnderPrivateVar_HasOneIdentity`
are premise tests: `main` already substituted a symlinked ANCESTOR of the path it was handed, so that
was never the broken case. What it could not do is re-walk a link's TARGET, and the seven above are
that. `Run_TheSameFolderNotOnTheProtectedList_DeletesTheEightDayCapture` is the paired deleting test
and passes before and after by design - it is what makes the two protection tests mean something.

---

## What this does NOT prove

Stated here rather than left to be found.

* **No run on this machine touched Linux or Windows.** The Linux suite ran here on APFS on a Mac, and
  the Windows gate cannot be run on a Mac at all - only that Core still compiles for
  `net8.0-windows10.0.19041.0` (`-p:EnableWindowsTargeting=true`). Both were then run by CI on PR
  #246 and both passed (the table above), which is what closes AC2 on the platform and AC3's Windows
  arm. What CI does NOT cover: `scripts\gui-smoke.ps1`, the WPF Storage tab and the REST
  `/housekeeping` surface - all Windows-only, none of them touched by this change, and #235 put the
  first two out of scope for Mac anyway.
* **No Linux machine ran the macOS harness.** `run-mac-proof.sh` is macOS-only by construction, and
  there is no Linux equivalent of it. On Linux the protected-folder behaviour rests on the eight unit
  tests, not on a harness.
* **The link ceiling is tested on `FollowEveryLink`, not through `Resolve`.** A path that leads
  through itself never reaches the walk: the operating system refuses to resolve it, so
  `Directory.Exists` is false and `Resolve` returns before the walk begins. The ceiling exists for
  the case where the operating system would resolve a path and this code would not, and the test
  calls the walker directly - which is why the walker is `internal` rather than `private`. A guard
  with no test is a guard nobody has seen work.
* **Nothing here says the recorder records.** Every file in the harness and in the tests is
  fabricated with plain bytes. No screen was captured, no microphone opened, no ffmpeg run by these
  tests.
* **The shipped macOS product still cannot hit this.** Nothing fills `ProtectedCaptureFolders` on
  macOS today, which is why #244 is a latent defect there rather than a live one. It becomes live
  when #240 lands. The guard is live on Windows now, through a different code path.
* **Case folding was not changed.** `SameFolder` compares case-insensitively on macOS and Windows and
  case-sensitively on Linux, as before; APFS can be configured case-sensitively, and on such a volume
  that comparison is more permissive than the filesystem. Out of scope here, unchanged by this fix,
  and worth an issue of its own.
* **One disclosed side effect of the harness run**, the same one PR #242 disclosed: `$HOME` does not
  redirect .NET's `SpecialFolder` on macOS, so the CLI steps appended ordinary log lines to this
  machine's real AgentEyes log. Nothing in `~/Movies/AgentEyes` was written - the library survey in
  the harness is read-only, and every fabricated recording lived in the scratch folder. The survey's
  output (section 8 of `evidence/06-mac-proof-harness.txt`) is replaced by a one-line redaction
  marker: it described the owner's real library, which is private. No claim in this README rests on
  it; the harness result, its 80 checks and its exit code are unchanged.
