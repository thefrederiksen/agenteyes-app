# Issue #235 on macOS - the verification record

The proof committed with PR #236 was taken on Windows and driven through the WPF Storage tab. This
is the same ruling verified on macOS, against the real `AgentEyes.Core`, on an Apple-silicon Mac
running macOS 26.5.2 (Darwin 25.5.0, arm64) with SDK 10.0.403 building `net8.0`.

Re-take it with one command, from the repository root:

    docs/cencon/proof/issue-235/mac/run-mac-proof.sh

It empties `evidence/` and regenerates every file in it, so no file from an older run can be carried
forward as though this run had produced it. It exits 0 only when all three of these hold:

- `AgentEyes.Core` compiles (`--no-incremental`, so "Build succeeded" cannot come from a build that
  compiled nothing) and `tests/AgentEyes.Tests.Mac` is green;
- the harness reports **exactly** the number of checks the runner expects - the count is written down
  in `run-mac-proof.sh` (`expected_checks`) and matched as a whole line, so a check that stops
  running fails the run instead of passing a smaller sweep off as "all of them";
- the installed service's own periodic housekeeping pass is evidenced in its log.

**On `main` at `7d3a5b9` it exits 0: all 96 checks pass.** The four `M10` checks that failed when
this record was first written are the defect it found - issue #244, fixed by PR #246 - and they are
green here on the same machine and the same path shape that exposed it. `evidence/00` names the
commit of `main` that each run measured; the proof branch's own commit carries only documents.

Scratch goes under `$TMPDIR` by default, which on macOS lives under the `/var` symlink. That is
deliberate: an earlier run of this same harness under `/private/tmp` passed every check, because a
canonical base hides issue #244 entirely. `evidence/06b` still records both bases, so the fix is
shown holding where the defect lived and where it was invisible.

## What this run may touch, and what it refuses

The harness deletes its scratch directory whole, so it is guarded rather than trusted
(`PrepareScratch` in `harness/Program.cs`, checks `M14`):

- The guard runs **before** the isolation redirect. A redirect cannot protect a path that was
  already deleted on the way to installing it.
- It refuses any path that is, holds, or sits inside one of this user's real folders - Movies,
  Pictures, Music, Documents, Desktop, Application Support, the home directory, the volume root -
  resolved live, with every symbolic link on the way followed so one folder cannot read as two.
- It refuses to empty a directory that does not carry its own stamp file. A directory whose contents
  it cannot account for is somebody's data, and it is refused whole rather than emptied.
- `run-mac-proof.sh` runs no delete of its own. The only directory it removes is `evidence/`, which
  is its own output directory inside this repository and is named by the script, not by the caller.

The one disclosed side effect: a CLI run appends ordinary log lines to the real
`~/Library/Application Support/AgentEyes/logs`, because overriding `HOME` does not move .NET's
special folders on macOS. No recording and no capture outside the scratch directory is read or
written.

## What this corpus may say about this machine

`evidence/11` and `evidence/12` are measurements of a real machine, and this repository is public,
so they are deliberately blunt: no recording name, no exact recording count, no exact byte total.
`survey-library.py` prints proportions of the library and totals rounded to the nearest GB, and does
not carry a recording's name in a variable at all, so a later edit of its reporting cannot print one;
where a manifest is unreadable it prints that manifest's position in the listing and the exception
TYPE, never the name or the message, which would carry the path. `survey-service.py` prints only the
service's pass START lines, which carry the trigger, the `reportOnly` flag and the root - never the
`done` lines, which carry counts and sizes. And the runner does not take either script's word for it:
it fails the run if `evidence/12` contains a recording-name shape (`YYYY-MM-DD_HHMMSS`) or a
comma-grouped figure.

## Why a macOS run was needed at all

Four of the behaviours the ruling rests on are code paths a Windows run cannot reach:

| path | why Windows proof says nothing about it |
|---|---|
| `AppDataPaths.Pictures` | the `#else` branch - `MyPictures` with `DoNotVerify`, not the shell known folder |
| `FolderIdentity.Resolve` | the `#else` branch follows symbolic links itself instead of calling `GetFinalPathNameByHandle`. This is where issue #244 was found: on Windows one call canonicalizes the whole path, so the defect could not exist there |
| `HousekeepingCapturePlan.SameFolder` | compares case-INsensitively on macOS; the volume this ran on is case-insensitive (measured, `M11`) |
| who supplies the settings | on Windows `Config` does. On macOS **nothing does** - `agenteyes serve` constructs `RepairService` and never assigns `HousekeepingSettings`, so the pass runs on `HousekeepingSettings`' own defaults |

## What is here

| file | what it is |
|---|---|
| `harness/` | the verification harness - not product code, not in `AgentEyes.sln`. Named `AgentEyes.Tests.Mac` only so the product's existing `InternalsVisibleTo` lets it construct the internal housekeeping types. It redirects LocalAppData, Videos and Pictures into a scratch folder before any path is resolved, behind the delete guard described above. |
| `survey-library.py` | a read-only, anonymised survey of this machine's own library: what the v1.13.0 defaults would act on. It never writes. |
| `survey-service.py` | a read-only measurement of the INSTALLED service: its version, and its own periodic housekeeping pass read from its log by `trigger=repair-pass`, so this run's own CLI passes cannot be mistaken for it. It never writes. |
| `run-mac-proof.sh` | the whole run, including the home-path scrubbing the evidence guard requires (#173). |
| `evidence/00`-`03` | the machine and the commit measured, the Core build, the macOS test suite, and the real macOS paths |
| `evidence/04`-`05` | the 96 checks, and the before/after listings and reports they are read from |
| `evidence/06`-`09` | the shipped `agenteyes housekeep` CLI on macOS: report, refusal, apply, and the before/after diff |
| `evidence/06b` | `FolderIdentity.Resolve` on a symlinked alias, under a canonical base and under `$TMPDIR` - the probe that found issue #244, now showing the fix |
| `evidence/10` | the probe behind F2: what the large-file tier does to three 8-day recordings with **no transcript** - an audio one, a screen recording with a microphone, and a SILENT screen recording. It asserts the outcome for each, in both directions, so a change either way fails the run |
| `evidence/11`-`12` | the installed service's own pass, and the anonymised survey of this machine's library |

## What the 96 checks cover

- `M1` the settings a macOS host really gets (7 / 365 / real deletion, with no config file anywhere)
- `M2` `ValidateAges` at seven pairs
- `M3` an 8-day recording decays to its text and stays in the Library
- `M4` the exact 7-day boundary
- `M5` 6 days untouched byte for byte
- `M6` 365 and 366 gone entirely, 364 keeps its text, no half-deleted folder left
- `M7` a pinned 400-day recording untouched and reported as pinned
- `M8` the report-only pass changes nothing and plans the same steps
- `M9` the capture filter: the 7- and 8-day captures go; a 6-day one, a renamed one, a wrong-case
  prefix, a `.jpg`, another tool's screenshot and anything in a subfolder all stay
- `M10` a capture folder reached through a **symbolic link** to the protected folder is refused by
  identity, and the protected folder is untouched (the four checks issue #244 failed)
- `M11` the protected folder spelled in a different case is still refused
- `M12` a second pass reclaims nothing
- `M13` `Enabled = false` does nothing and says why
- `M14` the harness's own delete guard refuses the recordings root, the captures folder, the
  application-support folder, the home directory, its parent and the volume root; refuses a
  directory it did not stamp, leaving the file in it; and still resets a directory it did stamp

## What this does NOT prove - stated, not left to be found

- **The Storage tab.** AC1, AC2, AC3 and AC11 are the WPF dialog and the `Config` upgrade. Both are
  Windows-only code (`AgentEyes.App` targets `net8.0-windows`), which #235 put out of scope for
  Mac/Linux. On macOS the two ages are **not settable at all** - F1 below, now issue #240.
- **`GET /housekeeping`.** That endpoint is `AgentEyes.App`'s `RestServer`. The macOS headless
  service runs `HeadlessControlServer`, which has no housekeeping route.
- **The 60 unit tests in `tests/AgentEyes.Tests/StorageSettingsTests.cs`.** That project targets
  `net8.0-windows`, so it cannot run here. The harness exercises the same boundaries against the
  real `AgentEyes.Core` assembly instead; it is not a substitute for those tests on Windows.
- **A real recording.** Every recording in the harness is fabricated, with plain bytes standing in
  for media, so no ffmpeg runs. Nothing here says the recorder records.
- **The 15-minute timer firing in this process.** `RepairService.Start`'s timer was not waited on.
  What is proven is that the pass the timer calls (`ReduceFootprintAsync` -> `HousekeepAsync`)
  deletes for real on the settings a macOS host has, and separately that the INSTALLED service runs
  that same pass on that interval (`evidence/11`, measured by `trigger=repair-pass` and tied to the
  running process's pid).
- **What v1.13.0 would delete here, observed.** The figures in `evidence/12` are computed from the
  manifests and the files on disk by a script that never deletes, using the product's rules
  re-implemented in Python rather than the product's own code. v1.13.0 is not installed on this
  machine.
- **PR #245's own tests.** I did not review or re-run them. What is here is the behaviour of the
  merged result, measured on macOS: `evidence/10`.

## Findings

**F1 - on macOS the two ages are not settable, which is half of what the issue is called.** The
headline is "both settable". On macOS nothing reads a config for them and there is no Storage tab,
so `HousekeepingSettings`' compiled defaults are the whole story: 7 days, 365 days, real deletion,
no Preview button, and no way to turn it off short of stopping the service. #235 listed the Mac/Linux
settings UI as out of scope with the note that "its Core behaviour comes along for free" - the
behaviour did; the control did not. **Now tracked as issue #240.**

**F2 - the large-file tier did not require a transcript to exist, and on this machine none does.
FIXED on `main` by PR #245 (`3d8f936`); what follows was measured at `ef76bfc`.**
`HousekeepingPlan` computes a `transcribed` flag and Tier 0 honours it, but the expiry condition is
`KeepVideoDays > 0 && ageDays >= KeepVideoDays && keeperOnDisk` - the flag is not consulted. The
step's own reason line says the recording "expires to its source of truth (transcript, walkthrough,
manifest)" while there may be no transcript. `evidence/10` shows an 8-day audio recording reduced to
a manifest and a thumbnail. `evidence/12` measures the real library on this Mac: **every recording
in it is unpinned, at least 7 days old, and has no transcript on disk; about 12 GB sits in the files
the tier would take**, and 44% of them have no `audio_16k.wav` left to transcribe from later. The
installed v1.12.0 service runs that pass every 15 minutes today with `reportOnly=True`
(`evidence/11`); v1.13.0 makes the same pass delete. **Tracked as issue #243 and fixed by PR #245,
merged into `main` at `3d8f936`:** once the large-file age comes for a recording that has no usable
transcript and has audio to transcribe, the recording is kept WHOLE and the report says why.
`evidence/10` measures that holding. What the fix does NOT cover is F5 below.

**F5 - the transcript guard does not cover a recording that can never be transcribed, and about a
quarter of this machine's library is in that class.** This is not a defect in PR #245 - it is what
#245's own comment says: `HasAudioToTranscribe` is false for a native screen recording with no
microphone and no audio file, so "no transcript can ever be made" and the large-file age takes its
video as before. The consequence is the one issue #243 was raised about, for a different class of
recording: a silent screen recording older than 7 days is reduced to a manifest and a thumbnail, with
no transcript and nothing readable left. `evidence/10` asserts it happening to a fabricated silent
recording; `evidence/12` measures this machine with the product's own two predicates
(`HasUsableTranscript` and `HasAudioToTranscribe`, re-implemented in the survey): of the recordings
with no usable transcript, **#245 keeps 73% whole and still strips 27%** - and the files it would
still take come to **under 1 GB**, against about 12 GB before the fix. So the exposure here is far
smaller than it was, and it is not zero. Whether a silent screen recording should keep its video past
7 days is the owner's ruling to make, not a defect to file.

**F3 - a stale comment now documents a safety property the code no longer has.**
`RepairService.HousekeepingSettings` is documented as "Defaults to `HousekeepingSettings`' own
defaults, which are report-only. A host that never sets this therefore never deletes anything, which
is the right way round for a default." #235 inverted that default, and the host that never sets it is
the macOS and Linux headless service. **Still true of `main` at `7d3a5b9`, and tracked nowhere.**

**F4 - the protected-folder check could fail OPEN on macOS, and the failure direction was deletion.**
`FolderIdentity.Resolve`'s non-Windows branch walked a path component by component and, where a
component was a symbolic link, replaced the path so far with the link's target - without re-walking
that target's own components, which `Path.GetFullPath` does not canonicalize. One folder then had
two identities, the protected-folder comparison found them different, and the housekeeper cleaned the
folder it exists to protect. `/var -> private/var` and `/tmp -> private/tmp` are on every Mac.
Windows cannot see this: `GetFinalPathNameByHandle` canonicalizes the whole path in one call.
**Issue #244, fixed by PR #246 (every substitution restarts the walk, with a link ceiling), merged
into `main` at `ef76bfc`.** `evidence/06b` now measures `SameFolder` as True under both bases, and
the four `M10` checks are green. Nothing on macOS populates `ProtectedCaptureFolders` yet, so the
hazard was not reachable in the shipped product - it would have become reachable the moment issue
#240 wires those lists up, which is precisely when someone would have assumed this code was already
verified.
