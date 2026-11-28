# Issue #235 on macOS - the verification record

The proof committed with PR #236 was taken on Windows and driven through the WPF Storage tab. This
is the same ruling verified on macOS, on `main` at `611284b`, on an Apple-silicon Mac running
macOS 26.5.2 (Darwin 25.5.0, arm64) with SDK 10.0.403 building `net8.0`.

Re-take it with one command, from the repository root:

    docs/cencon/proof/issue-235/mac/run-mac-proof.sh

It regenerates every file in `evidence/` and exits 0 only when the macOS gate and all 80 harness
checks pass. **On `main` today it exits 1, for two separate reasons, and both are findings rather
than noise:**

- the macOS test suite is red from issue #238 (nothing to do with #235).
  `evidence/02b-mac-tests-with-pr241.txt` (taken by hand, not by the script) is the same suite with
  PR #241 applied: Passed 445, Failed 0.
- **4 of the 80 checks fail**, all of them `M10`: a capture folder reached through a symbolic link to
  the protected folder is NOT recognised, and its contents are deleted. See finding F4 - it is a
  defect in code no Windows run can reach.

**76 of 80 pass**, and they are the ones that carry the owner's ruling: both ages, both tiers, every
boundary, the pin, the capture filter and the preview.

Scratch goes under `$TMPDIR` by default, which on macOS lives under the `/var` symlink. That is
deliberate: an earlier run of this same harness under `/private/tmp` passed all 80 checks, because a
canonical base hides F4 entirely. Pass a canonical directory as the argument and the four M10 checks
go green while the defect is still there - which is exactly why `evidence/06b` records both.

## Why a macOS run was needed at all

Four of the behaviours the ruling rests on are code paths a Windows run cannot reach:

| path | why Windows proof says nothing about it |
|---|---|
| `AppDataPaths.Pictures` | the `#else` branch - `MyPictures` with `DoNotVerify`, not the shell known folder |
| `FolderIdentity.Resolve` | the `#else` branch follows symbolic links component by component instead of calling `GetFinalPathNameByHandle` |
| `HousekeepingCapturePlan.SameFolder` | compares case-INsensitively on macOS; the volume this ran on is case-insensitive (measured) |
| who supplies the settings | on Windows `Config` does. On macOS **nothing does** - `agenteyes serve` constructs `RepairService` and never assigns `HousekeepingSettings`, so the pass runs on `HousekeepingSettings`' own defaults |

## What is here

| file | what it is |
|---|---|
| `harness/` | the verification harness - not product code, not in `AgentEyes.sln`. Named `AgentEyes.Tests.Mac` only so the product's existing `InternalsVisibleTo` lets it construct the internal housekeeping types. It redirects LocalAppData, Videos and Pictures into a scratch folder before any path is resolved. |
| `survey-library.py` | a read-only survey of this machine's own library: what the v1.13.0 defaults would act on. It never writes. |
| `run-mac-proof.sh` | the whole run, including the home-path scrubbing the evidence guard requires (#173). |
| `evidence/00`-`03` | the machine, the Core build, the macOS test suite (on `main` and with #241), and the real macOS paths |
| `evidence/04`-`05` | the 80 checks, and the before/after listings and reports they are read from |
| `evidence/06`-`09` | the shipped `agenteyes housekeep` CLI on macOS: report, refusal, apply, and the before/after diff |
| `evidence/06b` | the probe behind F4: `FolderIdentity.Resolve` on the same folder under a canonical base and under `$TMPDIR` |
| `evidence/10` | the probe behind F2: what the large-file tier does to a recording with **no transcript** |
| `evidence/11`-`12` | read-only measurements of the installed v1.12.0 service and the 94 recordings in this machine's library |

## What the 80 checks cover

`M1` the settings a macOS host really gets (7 / 365 / real deletion, with no config file anywhere) ·
`M2` `ValidateAges` at seven pairs · `M3` an 8-day recording decays to its text and stays in the
Library · `M4` the exact 7-day boundary · `M5` 6 days untouched byte for byte · `M6` 365 and 366 gone
entirely, 364 keeps its text, no half-deleted folder left · `M7` a pinned 400-day recording untouched
and reported as pinned · `M8` the report-only pass changes nothing and plans the same steps ·
`M9` the capture filter: the 7- and 8-day captures go; a 6-day one, a renamed one, a wrong-case
prefix, a `.jpg`, another tool's screenshot and anything in a subfolder all stay · `M10` a capture
folder reached through a **symbolic link** to the protected folder is refused by identity, and the
protected folder is untouched - **these four FAIL, see F4** · `M11` the protected folder spelled in a
different case is still refused · `M12` a second pass reclaims nothing · `M13` `Enabled = false` does
nothing and says why.

## What this does NOT prove - stated, not left to be found

- **The Storage tab.** AC1, AC2, AC3 and AC11 are the WPF dialog and the `Config` upgrade. Both are
  Windows-only code (`AgentEyes.App` targets `net8.0-windows`), which #235 put out of scope for
  Mac/Linux. On macOS the two ages are **not settable at all** - see the findings below.
- **`GET /housekeeping`.** That endpoint is `AgentEyes.App`'s `RestServer`. The macOS headless
  service runs `HeadlessControlServer`, which has no housekeeping route.
- **The 60 unit tests in `tests/AgentEyes.Tests/StorageSettingsTests.cs`.** That project targets
  `net8.0-windows`, so it cannot run here. The harness exercises the same boundaries against the
  real `AgentEyes.Core` assembly instead; it is not a substitute for those tests on Windows.
- **A real recording.** Every recording in the harness is fabricated, with plain bytes standing in
  for media, so no ffmpeg runs. Nothing here says the recorder records.
- **The 15-minute timer firing.** `RepairService.Start`'s timer was not waited on. What is proven is
  that the pass the timer calls (`ReduceFootprintAsync` -> `HousekeepAsync`) deletes for real on the
  settings a macOS host has, and the installed service's own log shows the same pass running every
  15 minutes under v1.12.0 (`evidence/11`).

## Findings

**F1 - on macOS the two ages are not settable, which is half of what the issue is called.** The
headline is "both settable". On macOS nothing reads a config for them and there is no Storage tab,
so `HousekeepingSettings`' compiled defaults are the whole story: 7 days, 365 days, real deletion,
no Preview button, and no way to turn it off short of stopping the service. #235 listed the Mac/Linux
settings UI as out of scope with the note that "its Core behaviour comes along for free" - the
behaviour did; the control did not.

**F2 - the large-file tier does not require a transcript to exist, and on this machine none does.**
`HousekeepingPlan` computes a `transcribed` flag and Tier 0 honours it, but the expiry condition is
`KeepVideoDays > 0 && ageDays >= KeepVideoDays && keeperOnDisk` - the flag is not consulted. The
step's own reason line says the recording "expires to its source of truth (transcript, walkthrough,
manifest)" while there may be no transcript. `evidence/10` shows an 8-day audio recording reduced to
a manifest and a thumbnail. `evidence/12` measures the real library on this Mac: **94 recordings, all
unpinned, all at least 7 days old, none with a transcript on disk, 12.2 GB in the files the tier
would delete**, and 41 of them without even an `audio_16k.wav` left to transcribe later. The
installed v1.12.0 service runs that pass every 15 minutes today with `reportOnly=True`
(`evidence/11`); v1.13.0 makes the same pass delete.

**F4 - the protected-folder check can fail OPEN on macOS, and the failure direction is deletion.**
`FolderIdentity.Resolve`'s non-Windows branch walks a path component by component and, where a
component is a symbolic link, replaces the path so far with the link's target. It then carries on -
but it never re-walks the substituted target's own components, and `Path.GetFullPath` does not
canonicalize symbolic links. Measured in `evidence/06b` on one folder, two ways:

    the folder itself, under $TMPDIR : /private/var/folders/.../SharedShots   (the walk resolved /var)
    a symbolic link to that folder   : /var/folders/.../SharedShots           (the target, taken verbatim)
    SameFolder(the two)              : False

So the alias is not recognised as the protected folder, and `evidence/04` shows the housekeeper
deleting the 40-day capture sitting inside it. Under `/private/tmp` the same test passes, because
there is no symlinked ancestor to expose the gap - which is how a run can "pass" and prove nothing.
`/var -> private/var` and `/tmp -> private/tmp` are on every Mac. Windows cannot see this:
`GetFinalPathNameByHandle` canonicalizes the whole path in one call. The root cause is the missing
re-walk, not the comparison: resolution should restart from the substituted target (with a depth
limit) until no component is a link.

How much it matters today: on macOS nothing populates `ProtectedCaptureFolders` - only
`AgentEyes.App` does, and that is Windows-only - so there is currently no protected folder on macOS
for this to miss. It becomes a live hazard the moment the Mac/Linux Storage settings follow-up wires
those lists up, which is precisely when someone will assume this code was already verified.

**F3 - a stale comment now documents a safety property the code no longer has.**
`RepairService.HousekeepingSettings` is documented as "Defaults to `HousekeepingSettings`' own
defaults, which are report-only. A host that never sets this therefore never deletes anything, which
is the right way round for a default." #235 inverted that default, and the host that never sets it is
the macOS and Linux headless service.
