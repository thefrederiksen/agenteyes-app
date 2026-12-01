# Issue #264 - QA round 3 (after review gate bounce 2, commit 35abd50) - FAIL

QA verdict: **FAIL -> flow:qa-failed**. One defect. Everything the gate named is fixed; the
exclusion is not complete.

## What was verified and holds

- Gate defect 1 (repair/housekeeping during a move): fixed. `RepairService.RunAsync`
  (src/AgentEyes.Core/RepairService.cs:233) and `HousekeepAsync` (:651) take the root hold;
  `RecordingGuard.TryBeginMove` (src/AgentEyes.Core/RecordingGuard.cs) decides under the same lock
  as `TryEnterRootWork`, so there is no check-then-act window between a move and a hold.
- Gate defect 2 (Open clips folder created a missing configured folder): fixed. Tray and Always-on
  page go through `AlwaysOnOptions.PrepareClipsFolderToOpen` -> `RecordingsFolderSetting.RequireRoot`;
  Desktop `TrayController.OpenRecordingsFolder`, the Desktop library watcher and the test report
  save also go through `RequireRoot`. A grep of every `Directory.CreateDirectory` under the root found
  no other creator of a missing configured root.
- Hold release: every hold is `using`-scoped or released in a `finally`
  (`MoveProgressWindow.RunAsync` disposes the move handle in `finally`, cancel included;
  `AlwaysOnEngine` releases on both Stop paths and on a failed start, and a losing concurrent start
  disposes only its own hold). Holds nest, `TryBeginMove` is non-blocking (refuses, never waits),
  and `MoveEnded` is raised outside the lock, so no deadlock path was found.
- The three regression tests fail with their fix removed and pass with it
  (see "Regression tests" below).
- Gate: `dotnet build AgentEyes.sln -c Release` -> Build succeeded, 0 Error(s).
  `dotnet test AgentEyes.sln -c Release` -> AgentEyes.Tests 2847 passed, 0 failed, 24 skipped;
  AgentEyes.Tests.DesktopApp 58 passed, 0 failed.
- `gh pr checks 265`: windows, linux, macos, evidence-identity all pass.

## Defect: two in-process writers of the recordings folder take no hold

The commit says a move "excludes every writer of the folder". Two user-started, minutes-long
writers in the tray app do not take the hold and are invisible to the move's busy check
(`RecordingsFolderUi.CurrentBusyReason`: recording state, always-on, `PostRecording.IsBusy`,
`RecordingGuard.RootWork`):

1. **Build walkthrough** - Library button, `MainWindow.xaml.cs:1768`
   `Task.Run(() => Package.Run(dir, 5.0, null))`. It claims only a `RecordingWorkset` Stage
   (:1757), runs Whisper for minutes, then writes `transcript.json`, `transcript.txt`,
   `transcript.<lang>.vtt`, `walkthrough.html` and `shots/` into the recording directory
   (src/AgentEyes.Core/Package.cs:191, :235, :406-424). No `EnterRootWork` anywhere in Package.cs.
2. **Import video** - Library button (`MainWindow.xaml.cs:2009`) and REST `POST /import`
   (`RestServer.cs:247`) -> `VideoImport.RunAsync` (src/AgentEyes.Core/VideoImport.cs:125-175):
   `NewDir` (guard checked once, no hold), then `File.Copy` of the whole video, ffmpeg audio
   extract, hosted transcription, manifest writes - all under the root, all without a hold.

Either one can be running when the owner presses Move, and nothing refuses the move. An import
started during a move is refused by `NewDir`; a walkthrough build started during a move is not
refused at all.

### Failure (reproduced)

A walkthrough build is in flight on a recording when the owner presses Move recordings. The
mover copies and verifies the recording's transcript files, commits the setting, and in the delete
phase deletes the old copies. The Whisper step then finishes and `Package.WriteTranscript` writes
the new transcript at the same paths in the OLD folder. The mover's late-file scan skips every
path that was in the plan (src/AgentEyes.Core/RecordingsMover.cs:436-441), so the new files are
not reported. Result:

- the move reports success with **zero leftovers**;
- the setting points at the new folder, which holds the **stale** transcript;
- the **newer** transcript exists only in the old folder, unlisted, and the old root is not removed.

This is the same outcome the gate rejected for the mux resume (finished file left only in the old
folder, not listed), reached through a writer the fix did not cover. It also breaks AC2 under this
scenario ("the old root holding no files").

Expected: a move cannot begin while a walkthrough build or a video import is writing under the
root (and the Move window names it), and neither can start while a move holds the root - the same
`TryEnterRootWork` / `EnterRootWork` rule the other writers follow.

Actual: the move is granted (`RecordingGuard.RootWork` empty, `TryBeginMove` returns null) and the
writer keeps writing into the old folder.

### Reproduction

Probe: `docs/cencon/proof/issue-264/qa-round3-probe.cs.txt` (an xUnit test; copy it to
`tests/AgentEyes.Tests/QaProbe264Round3.cs` to run). It builds an old root with one recording,
asserts `TryBeginMove` is granted with nothing holding the root (what a walkthrough build or import
leaves it), runs `RecordingsMover.RunAsync`, and at the delete phase calls
`Package.WriteTranscript` exactly as `Package.Run` does at its end. Every assertion of the bad
outcome holds:

```
dotnet test tests/AgentEyes.Tests -c Release --filter FullyQualifiedName~QaProbe264Round3
  Passed AgentEyes.Tests.QaProbe264Round3.WalkthroughBuildDuringMove_RewritesTranscriptAfterDeletePhase_NewerCopyLeftUnlistedInOldFolder [112 ms]
```

(The probe PASSING is the failure: it asserts zero leftovers, the newer transcript only in the old
folder, the stale one in the new folder, and the old root not removed.)

### What a fix must cover (QA's reading, not a design)

- `Package.Run` (walkthrough build, UI and CLI) and `VideoImport.Run` (UI, REST, CLI) hold the
  root for their whole run, refused with `MoveHoldsRootMessage` during a move.
- A regression test for each that fails without the hold: a move is refused while it runs, and it
  is refused while a move runs.
- Worth considering in the same fix: the late-file scan treats a planned path that reappeared after
  its delete as "ours" and stays silent. Reporting a planned path whose file exists after the delete
  loop as a leftover would make any remaining writer visible instead of silent.

## Judgement on the known limit (exclusion is per process)

A hand-started `agenteyes.exe` during a move is not excluded. QA's judgement: **acceptable as a
documented limit, not a blocker for this issue**, for these reasons:

- The mover never deletes a file it cannot prove it copied: a changed file is kept as a leftover
  (size/stamp check, RecordingsMover.cs:412-420), a new file is kept and listed. So a CLI writer
  cannot make the mover destroy data.
- `agenteyes housekeep` is report-only unless `--apply` is passed. With `--apply`, a delete of a
  not-yet-copied file fails the move before the switch (setting unchanged), and the file was one
  housekeeping meant to remove anyway.
- What a CLI writer CAN cause is the same silent divergence as the defect above (a rewrite at a
  planned path after its delete). Two concurrent tools started by the owner by hand are outside
  what the tray app can see; a cross-process lock (a named mutex the CLI's writers take) is the
  real fix and belongs in its own issue.
- The planned-path-reappeared report suggested above would also make this case visible.

It does not on its own break "nothing is lost". The in-process gap above does break the gate's
rule, because both writers are reachable from the app's own Library and REST API.

## Regression tests (fix removed -> fail; fix present -> pass)

With the holds in `RepairService.RunAsync` / `HousekeepAsync` removed and
`PrepareClipsFolderToOpen` reverted to `RecordingPaths.Root` (scratch edit, restored with
`git checkout -- src`):

```
Failed RecordingsFolderGlobalTests.OpenClipsFolder_ConfiguredRecordingsFolderMissing_RefusesAndCreatesNothing
  Assert.Throws() Failure: No exception was thrown
Failed RecordingsFolderGlobalTests.RepairPass_WhileAMoveHoldsTheRoot_IsSkippedAndHousekeepingNeverRuns
  Assert.Equal() Failure: Values differ (Expected: 0)
Failed RecordingsFolderGlobalTests.BeginMove_WhileARepairOrHousekeepingPassRuns_IsRefusedNamingThePass
  Assert.Contains() Failure: Sub-string not found
Failed!  - Failed: 3, Passed: 0
```

With the commit as pushed, all three pass inside the full suite (2847 passed, 0 failed).

## Acceptance criteria

AC1, AC3, AC5-AC11: no change in this round affects them adversely; the round 2 proof stands and
AC11 was re-run here (green). AC4: the cancel/resume tests pass. **AC2 fails under the scenario
above** (the move completes with a file left in the old root and unreported). 10 of 11 hold.
