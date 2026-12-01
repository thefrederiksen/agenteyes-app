# Issue #264 - Developer handoff to QA

Choose the recordings folder in Settings and move existing recordings to it.

This note is implementation context for QA, not proof. QA produces the running-app proof.

## What was built

| Piece | Where |
|-------|-------|
| The setting: `%LOCALAPPDATA%\AgentEyes\recordings-folder.json` (`{"Folder": "..."}`, null/absent = default `Videos\AgentEyes`). Lives in CORE so the tray app and the standalone CLI read the same file. `AppDataPaths.RecordingsRoot` -> `RecordingsFolderSetting.Root`, so `RecordingPaths.Root` and every existing reader follow it. A configured folder is returned as is even when missing - never created, never replaced by the default. A corrupt setting file throws naming the file (no silent default). | `src/AgentEyes.Core/RecordingsFolderSetting.cs`, `AppDataPaths.cs` |
| The record guard: refuses every recording start while a move runs or while the configured folder is missing. Called by `RecordingService.StartAudio/StartVideo/StartCamera` (Record button, tray, REST `/record/start`, CLI), `AlwaysOnEngine.Start`, and `RecordingPaths.NewDir` (backstop: no session folder is ever created mid-move or under a missing folder). | `src/AgentEyes.Core/RecordingGuard.cs` |
| The move: copy (to `<file>.aemove-part`, renamed into place), verify every file by size, THEN switch the setting, THEN delete the old copies and the empty old folders. Every verified copy is written to a move journal (`<new folder>\.agenteyes-move-journal.txt`); on a re-run only JOURNALED files at their size are trusted as already copied (resume), and the journal is deleted when the move completes. Any OTHER file already at a planned path in the new folder - same size or not - is a conflict: the move is refused before anything is copied, so a stranger is never overwritten and never mistaken for a copy (this is also what a target that is a junction/link to the current folder looks like, so that is refused too). Any copy error or size mismatch fails the move before the switch, nothing deleted, one log line per failed file. An old file that changed after it was copied, or cannot be deleted, is kept and listed as a leftover (log + result message); the old root is removed only when empty. | `src/AgentEyes.Core/RecordingsMover.cs` |
| `/status` gains `RecordingsFolder`, `RecordingsFolderError` (the missing-folder message, else null) and `RecordingsMoveInProgress`. | `RecordingService.cs` (`RecordStatus`) |
| Settings -> Storage: new "Recordings folder" block at the top: hint, read-only path, Change..., Open folder, Reset to default (link, enabled only when a folder is configured), the count/size line ("measuring..." first, measured off the UI thread), and a red error line when the configured folder is missing. The tab grew from 400 to 540 px tall to fit. | `src/AgentEyes.App/SettingsDialog.cs` |
| "Move recordings?" window (From, To, files + GB to move, free space, "Nothing is recording" check; Move recordings / Switch without moving / Cancel) and the "Moving recordings" progress window (bar, files and GB done of total, current file, Cancel; title-bar X = Cancel). | `src/AgentEyes.App/RecordingsFolderUi.cs` |
| Missing folder at startup: logged as ERROR and shown in a message box after startup; recording refused; Open folder (main window, tray, Settings) shows the message instead of creating the folder. | `App.xaml.cs`, `RecordingsFolderUi.Open` |
| Always-on clips: `AlwaysOnOptions.ClipsFolderFor(custom, root)` - custom "Save clips to" folder when set, else `<recordings folder>\AlwaysOn`. Clips under the default folder are inside the root, so a move carries them. | `AlwaysOnOptions.cs`, `AlwaysOnController.cs` |

Refusal rules in the "Move recordings?" window:
- Busy (recording running or finalizing, always-on on or starting, post-recording work in flight), nested target, or unwritable target: BOTH Move and Switch are hidden; the reason and fix are shown.
- Not enough free space (bytes still to copy vs free on the target drive, shown as GB needed / GB free), or files already in the new folder (conflicts): only Move is hidden; Switch stays (switching moves nothing).
- The busy check is re-run at the moment the move starts, AFTER the move guard is raised, and it reads the recording state UNDER the recording service's start lock (`RecordingService.StateUnderLock`), off the UI thread - so a start that already passed the guard is waited out and seen, and a later one is refused. "Switch without moving" runs the same way (`RecordingsFolderUi.SwitchWithoutMoving`).
- Opening the window never creates the chosen folder (the write probe goes to the nearest existing parent); the folder is created only by Move or Switch.
- Cancel after the switch: the progress window says "Too late to cancel" (checked against the worker's flag, not a queued progress report); a cancel that arrives during the last copy is honoured before the switch.

## Acceptance criteria -> how QA tests each

**SAFETY FIRST: never move, copy or delete the owner's real `C:\Users\<user>\Videos\AgentEyes`.** The move is
proven only between throwaway temp folders. The safe sequence on the live app:
1. Settings -> Storage -> Change... -> pick an empty temp folder `T1` -> **Switch without moving** (touches no files;
   the real recordings stay exactly where they are - check count/bytes of `Videos\AgentEyes` before and after).
2. Seed `T1` with N throwaway files (nested folders, known sizes; or make 1-2 short test recordings there).
3. Change... -> pick empty temp folder `T2` -> **Move recordings**. This is the move under test (T1 -> T2).
4. At the end: Reset to default -> **Switch without moving**, so the owner's app records to `Videos\AgentEyes` again.
   Confirm `recordings-folder.json` holds `"Folder": null` and `/status` `RecordingsFolder` is `...\Videos\AgentEyes`.

While steps 1-3 are in effect, the owner's live app records to the temp folder - keep the window short.

| AC | Implemented by | How to verify |
|----|----------------|---------------|
| AC1 block on Storage tab | `SettingsDialog` block; UIA ids `StorageRecordingsFolder`, `StorageRecordingsChange`, `StorageRecordingsOpen`, `StorageRecordingsReset`, `StorageRecordingsStats`, `StorageRecordingsError` | Open Settings (main window Settings button), select the Storage tab, PrintWindow screenshot. Default install shows `C:\Users\<user>\Videos\AgentEyes`. |
| AC2 move happy path | `RecordingsMover.RunAsync`; unit test `RunAsync_HappyPath_MovesEveryFileThenSwitchesThenDeletesOld` | Steps 1-3 above. Listing before/after of T1 and T2 (count, bytes: e.g. `Get-ChildItem -Recurse -File | Measure-Object Length -Sum`), plus `recordings-folder.json` and `/status` `RecordingsFolder`. Expect T1 gone (or empty), T2 with N files at the same relative paths and sizes. UIA ids in the windows: `MoveRecordingsWindow` (`MoveFrom`, `MoveTo`, `MoveFiles`, `MoveSpace`, `MoveBusy`, `MoveRefusal`, `MoveRecordings`, `MoveSwitchOnly`, `MoveCancel`) and `MoveProgressWindow` (`MoveProgressBar`, `MoveProgressCounts`, `MoveProgressFile`, `MoveProgressCancel`). For a progress-window screenshot, seed a few hundred MB so the copy lasts long enough. |
| AC3 library / new recording / CLI agree | `RecordingPaths.Root` reads the setting; the CLI reads the same file | After AC2: `GET /status` -> `RecordingsFolder` = T2; `GET /recordings` lists the moved ones (if seeded as real recordings); a short `POST /record/start` + `/record/stop` -> `Dir` is under T2. CLI: `agenteyes.exe housekeep` (report only - changes nothing) prints `root: T2`. Unit test `Set_ConfiguredFolder_EveryReaderFollowsIt`. |
| AC4 cancel + resume | Copy to `.aemove-part`, cancel before switch; resume skips journaled files | Unit tests `RunAsync_CancelledPartway_SettingUnchangedNothingLostAndRerunCopiesOnlyTheRest` and `RunAsync_ResumeAfterAFailedRun_DoesNotCopyTheVerifiedFilesAgain`. Conflict safety: `RunAsync_SameSizeFileAlreadyInTarget_RefusedAndTheOriginalIsNotDeleted`, `RunAsync_DifferentSizeFileAlreadyInTarget_RefusedAndNotOverwritten`, `RunAsync_TargetIsAJunctionToTheCurrentFolder_RefusedAndNothingDeleted`. Optional live: Cancel in the progress window, listing both folders, config still T1, Move again completes. |
| AC5 size mismatch | Per-file size check after copy; failures stop the move before the switch | Unit test `RunAsync_SizeMismatch_FailsNamingTheFileDeletesNothingAndDoesNotSwitch` (asserts the log line `size mismatch on <file>`, the exception names the file, old folder unchanged, commit never called). |
| AC6 refused while busy; `/record/start` refused during a move | `MoveRecordingsWindow` busy check; `RecordingGuard` in every start | Live: start a recording (or always-on), Change... -> pick a folder -> the window shows the refusal and no Move button. During a move (seeded large T1): `POST /record/start` -> error `a recordings-folder move is in progress ...`; `/status` `RecordingsMoveInProgress: true`. Unit tests `MoveInProgress_RecordingStartIsRefusedWithTheMoveMessage`, `RecordStart_OverTheControlApiDuringAMove_IsRefusedSayingAMoveIsInProgress` (real RestServer on a free port), `AlwaysOnStart_DuringAMove_IsRefusedAndTheRefusalIsInTheHistory`. |
| AC7 nested + free space | `RecordingsMover.NestingRefusal`, `SpaceRefusal` | Unit tests `NestingRefusal_*`, `SpaceRefusal_*`, `RunAsync_TargetInsideSource_RefusedBeforeAnythingIsCopied`, `WritableRefusal_*`. Screenshot: Change... -> pick a subfolder of the current root. |
| AC8 always-on clips | `AlwaysOnOptions.ClipsFolderFor` | Unit tests `ClipsFolderFor_NoCustomFolder_FollowsTheRecordingsFolder`, `ClipsFolderFor_CustomFolder_StaysOnTheCustomFolder`, `ClipsFolder_AlwaysOnControllerWithoutCustomFolder_FollowsTheSwitch`. |
| AC9 switch without moving | `RecordingsFolderUi.SwitchWithoutMoving` (guard + busy check + `Set`, no file touched) | Step 1 above: listing of the old folder (count, bytes) unchanged before/after; config value = new folder. Unit tests `SwitchWithoutMoving_Idle_SwitchesAndTouchesNoFile`, `SwitchWithoutMoving_Busy_RefusedAndSettingUnchanged`. |
| AC10 missing folder at startup | `ReportMissingRecordingsFolder`, `RecordingGuard`, `MissingConfiguredFolder` | With the app switched to a temp folder T1: quit the app, rename T1 away, start the app. Expect: log `[ERROR] [App] ReportMissingRecordingsFolder: The recordings folder T1 does not exist ...`, a message box naming T1, `/status` `RecordingsFolderError` set, `POST /record/start` refused with the same message, T1 NOT re-created, Settings shows the red line. Unit test `MissingConfiguredFolder_RefusesRecordingAndNeverCreatesTheFolder`. Then rename T1 back (or Switch to default). |
| AC11 build + test | - | `dotnet build AgentEyes.sln -c Release`: `Build succeeded. 0 Error(s)`. `dotnet test AgentEyes.sln -c Release`: AgentEyes.Tests 2840 passed / 0 failed / 24 skipped (2864), AgentEyes.Tests.DesktopApp 58 passed. New tests: `RecordingsFolderTests` (pure, temp folders) and `RecordingsFolderGlobalTests` (process-wide setting + guard, in a non-parallel collection). |

Smoke scope: a GUI check of the Storage tab and the two windows; one short API recording for AC3. No full
`run-all.ps1` sweep is needed.

Reminders for QA: drive the app with REST / UIA / PrintWindow, all of which work in the background; never
force-foreground and synthesize input without warning the human. The recording HUD is capture-excluded -
assert recording state with `/status` or UIA, not a screenshot.

## Notes and limits

- The move guard is per process (the tray app runs the move and owns recording). A separate `agenteyes.exe record`
  CLI process started during a move is not blocked by it; the move would leave that recording's new files in
  the old folder as leftovers (they are never deleted - only verified copies are).
- The move is refused, not merged, when the new folder already holds files at the paths being moved (see
  conflicts above). An empty or new folder is the expected target.
- Housekeeping, repair and post-recording passes may write into the old folder during a move; such files are
  never deleted (they changed after copying, or appeared after planning) and are reported as leftovers.

## Self-review (`/code-review`) and what changed because of it

A separate review pass of the first draft found: a same-size file already in the target trusted as a copy
(and the original deleted), a different-size one overwritten, a junction to the current folder deleting
every recording, a post-switch scan error reporting a finished move as "not moved", an always-on refusal
missing from the history, a start-vs-move race (state read without the lock; Switch took no guard), Cancel
claiming to cancel after the switch, the chosen folder created by merely opening the window, and a
misplaced doc comment. All fixed as described above, each with a test where one is possible.

Two coding-standard points are deliberate and stated here for the gate:
- **Try-catch outside entry points.** `RecordingsMover` catches `IOException`/`UnauthorizedAccessException`
  per file so ONE unreadable or locked file becomes a named failure (before the switch) or a listed leftover
  (after it) instead of aborting a 5 GB move halfway or reporting a finished move as failed. The catches are
  narrow, every one logs, and none swallows the fact - the move fails or reports the leftover.
- **Logging on pure helpers.** `RecordingsFolderSetting.Resolve/Normalize/MissingConfiguredFolder`,
  `RecordingGuard.RefusalReason` and `RecordingsFolderUi.BusyReasonFor/SettingValueFor` are pure or
  near-pure and run on every `RecordingPaths.Root` read and every `/status`; logging them would flood the
  log. The decisions they feed are logged where they are acted on (`EnsureCanRecord`, `Set`, the windows).

## CenCon impact

No component-map drift: one new Core setting file beside config.json, consumed through the existing
`AppDataPaths` choke point. Privacy posture (visible, controllable): improved control - the owner chooses
where recordings live; nothing becomes less visible. `TestIsolationTests` now also pins the setting file and
the default root inside the test run's folder.

## QA bounce 1 (evidence identity)

QA failed round 1 on the `evidence-identity` CI job: this note named the owner's home folder. Fixed:
- This note now writes the default folder as `C:\Users\<user>\Videos\AgentEyes`.
- Swept every file the PR adds or changes for a real user name, home path or email address, including
  the screenshots, which the text guard cannot read. Three PrintWindow screenshots showed the default
  folder with the real user name: `qa-ac1-storage-tab-default.png`, `qa-ac9-move-window-default-to-T1.png`
  and `qa-reset-to-default-window.png`. In each, only that path was repainted as
  `C:\Users\<user>\Videos\AgentEyes`. Every other pixel is QA's original capture.
- No change to `src/` or `tests/` since e4554fb.

## Review gate reject (bounce 2): what changed

The gate rejected PR #265 with two defects. Both are fixed at the root, and an audit of every path that
deletes, rewrites or creates files under the recordings root found more of each kind.

### Defect 1 - background passes could change the old folder during a move

Root cause: the move only looked at recording state. Nothing excluded the repair pass, housekeeping, or any
other writer.

Fix: `RecordingGuard` now has ONE exclusion, decided under ONE lock:
- Work that writes the recordings folder takes a hold (`TryEnterRootWork` / `EnterRootWork`) for as long as
  it runs. While a move or a switch holds the folder, a hold is refused.
- A move or a switch begins only through `TryBeginMove`. It is granted only when NO hold is out, and from
  then on every hold is refused until the move ends. The check and the grant are one statement for both
  sides, so there is no window where both run.
- The "Move recordings?" window shows what holds the folder ("AgentEyes is still working in the recordings
  folder (repair pass (timer)) ...") before Move is pressed. The move itself is refused atomically either way.
- When a move ends, `RecordingGuard.MoveEnded` fires and `RepairService` runs a pass against the folder that
  is current then, so work refused during the move is not left waiting for the 15-minute tick.

Holders, i.e. every path the audit found that writes under the root:

| Path | What it writes | Hold |
|------|----------------|------|
| `RepairService.RunAsync` (timer, startup, sign-in, recording finished) | resume (mux, thumbnail, transcript), titles, thumbnails, housekeeping, queue drain | whole pass; skipped while a move holds the folder |
| `RepairService.RunHousekeepingNowAsync` (API, Settings Preview / Clean up now) | housekeeping deletes and re-encodes | whole run; answers `NotRun` with the move sentence |
| `PostRecording.Run` / `Resume` | the post-recording sequence | whole sequence; refused leaves the recording unfinished on disk (it moves like any file) for the pass `MoveEnded` triggers |
| `PostRecordingQueue.Drain` | runs `PostRecording.Run` | does not start while a move runs; entries stay queued |
| Always-on (`AlwaysOnEngine`) | clips, disk-cap deletes | held from start until always-on is off, taken under the engine lock where the state turns on |
| `SubtitleBurner.Run`, `Translator.Run` (UI, REST, CLI) | burned video, translated transcript, manifest | refused with the move sentence |
| Library rename (main window, detail window), delete, on-demand thumbnail | manifest, delete, thumbnail | rename refused with the move sentence; delete reports it; thumbnail skipped |
| Headless `RecordingActions.Rename` / `Delete` | manifest, delete | refused with the move sentence |
| Test panel report | `<root>\_tests\report.json` | held; also reads the CURRENT root, not the one at class load |

### Defect 2 - Open clips folder created a missing configured folder

Root cause: several call sites ran `Directory.CreateDirectory` on the recordings root, or on a folder under
it (which creates the root too). The PR had fixed only "Open recordings folder".

Fix: `RecordingsFolderSetting.RequireRoot(who)` is now the ONE place a recordings root may be created. It
creates the DEFAULT folder on a fresh install, and throws with the missing-folder sentence for a missing
CONFIGURED folder. `PrepareToOpen` goes through it. Paths the audit found and moved onto it:

| Path | Before | Now |
|------|--------|-----|
| Open clips folder (tray item, Always-on page) | `CreateDirectory(<root>\AlwaysOn)` | `AlwaysOnOptions.PrepareClipsFolderToOpen`: root via `RequireRoot`, then the clips folder. A custom clips folder is created as before. The tray item now SHOWS the refusal instead of only logging it. |
| Desktop app `TrayController.OpenRecordingsFolder` | `CreateDirectory(RecordingPaths.Root)` | `RequireRoot` |
| Desktop app library watcher (`MainWindow.StartWatchingLibrary`) | `CreateDirectory(root)` | `RequireRoot`; the refusal is shown in the status line |
| Test panel report save | `CreateDirectory(<root>\_tests)` | `RequireRoot`, then `_tests` |

Already guarded and unchanged: `RecordingPaths.NewDir` and the always-on start (`RecordingGuard.EnsureCanRecord`),
`RecordingsFolderUi.Open`, and `SwitchWithoutMoving` (which creates the folder the owner just chose; that is
not the missing-folder case).

### Tests added (`RecordingsFolderGlobalTests`)

- `RepairPass_WhileAMoveHoldsTheRoot_IsSkippedAndHousekeepingNeverRuns` - defect 1 regression. Fails with
  the repair hold removed (checked).
- `BeginMove_WhileARepairOrHousekeepingPassRuns_IsRefusedNamingThePass` - the move is tried from INSIDE the
  housekeeping step, the moment the gate's failure needed it to start.
- `WorkHeldDuringAMove_PostRecordingResumeBurnAndTranslate_AllRefusedAndNothingClaimed`
- `AlwaysOn_HoldsTheRootWhileOn_SoAMoveCannotBeginUntilItIsOff`
- `MoveEnded_IsRaisedWhenTheMoveEnds`
- `OpenClipsFolder_ConfiguredRecordingsFolderMissing_RefusesAndCreatesNothing` - defect 2 regression. Fails
  with the old `CreateDirectory` put back (checked).
- `PrepareClipsFolderToOpen_RootPresentOrCustomFolder_CreatesTheClipsFolder`

Gate: `dotnet build AgentEyes.sln -c Release` 0 errors; `dotnet test AgentEyes.sln -c Release` 2847 passed,
0 failed, 24 skipped, plus DesktopApp 58 passed.

### How QA tests it

- AC10 / defect 2: configure a recordings folder, close the app, remove that folder (keep its parent),
  start the app. Use tray "Open clips folder" and the Always-on page's open-folder button: each shows the
  missing-folder sentence and the folder is still absent afterwards; `/status` still has `RecordingsFolderError`.
- Defect 1: with housekeeping on, open Settings -> Storage -> Change while a repair or housekeeping pass
  runs (Clean up now on a large folder, or right after launch while the startup pass runs): the Move window
  names the pass and offers no Move. During a long move, `POST /housekeeping/run` answers `notRun` with the
  move sentence, and the log shows `[RepairService] RunAsync: ... a recordings-folder move holds the
  recordings root; skipped` for a timer tick. After the move, the log shows a pass with
  `trigger=recordings-folder move ended`.

### Known limit, stated

The exclusion is per process, like the recording guard before it. The move runs in the tray app, which is
where recordings start and the background passes run. A separate `agenteyes.exe` command-line process (for
example `agenteyes housekeep` or a CLI recording) started by hand during a move is not excluded.

## QA bounce 3: what changed

QA round 3 (`qa-round3-defect.md`): Build walkthrough and Import video wrote under the recordings root
without the root hold, and the mover's late-file scan passed over a planned path that reappeared after its
delete. Owner decision 2026-12-01: fix exactly that, one more round.

### 1. The two writers hold the root

- `Package.Run` (Library "Build walkthrough", the background post-recording build, `agenteyes package`, the
  headless control server) takes `RecordingGuard.EnterRootWork("walkthrough build (<folder>)")` for the whole
  build, then runs the build (`Package.BuildStep`, default `Build`). Inside the post-recording pipeline it
  nests in that run's own hold.
- `VideoImport.RunAsync` (Library "Import video", REST `POST /import`, `agenteyes import`) takes
  `EnterRootWork("video import (<file>)")` for the whole import (folder creation, video copy, audio extract,
  transcription, manifest and thumbnail), then runs `VideoImport.ImportStep` (default `ImportAsync`).
- While a move runs, both are refused with `RecordingGuard.MoveHoldsRootMessage`
  ("a recordings-folder move is in progress - nothing in the recordings folder is changed until it finishes
  or is cancelled."). The Library shows it as "Package error: ..." / "Import error: ..."; REST `/import`
  answers the `UsageException` as a 400. While either runs, the Move window's busy reason names it (it
  reads `RecordingGuard.RootWork`) and `TryBeginMove` refuses.
- The step fields follow the `RepairService.HousekeepStep` pattern: replaceable so a test can stand inside
  the held region without Whisper, ffmpeg or the network; production never replaces them.

### 2. The mover reports a planned path that came back

`RecordingsMover.RunAsync`, after the delete loop: every file still in the old folder is a leftover. A
planned path that exists again after its delete is logged as "was written again in the old folder after its
delete - kept in the old folder" and listed in `Leftovers`; a file the delete loop already kept is listed
once, not twice. So any writer the exclusion misses shows up in the result instead of passing in silence,
and the old root is not reported removed.

### 3. Sweep for other writers without the hold

I grepped every manifest write, `File.Write*/Delete/Move/Copy/AppendAll` and `Directory.Delete/Move` in
`AgentEyes.Core` and `AgentEyes.App` and traced each one back to its entry point. Two more writers had no
hold. Both are now fixed:

- **Take cuts** (`TakeRecordingWindow.CutOne`): queued cuts write `takes/<id>/attempt-N.mp4` into the
  recording's folder and keep running after the continuous recording has stopped. Once it stops,
  recording state no longer keeps a move out. Each cut now holds the root (`take cut (...)`). If a move
  refuses it, it shows in the window's existing "Cutting ... FAILED" list, and the take is still in the
  continuous recording.
- **One-shot screenshot** (`RecordingService.Screenshot`, REST `/screenshot`): `NewDir` only checked the
  guard, and the folder, PNG and manifest were written after that check. It now holds the root across all
  three.

Everything else is held already: repair, housekeeping, post-recording and resume, always-on, burn,
translate, rename, delete, Library thumbnails and the test report. Some paths are covered by the
recording-state busy check instead: live recordings, `CameraCompose`/`AudioMix` (run inside post-recording)
and the recording's own screenshots. Some write outside the root: the Capture-tab snips go to Pictures, and
config, presets and logs go to LocalAppData. `StorageMigration` runs once at startup, before a move can begin.
The rest are CLI-only paths, covered by the limit below.

### Tests added

In `RecordingsFolderGlobalTests` (the non-parallel collection):
- `WalkthroughBuild_DuringAMove_IsRefusedWithTheMoveMessageAndNeverBuilds`
- `BeginMove_WhileAWalkthroughBuildRuns_IsRefusedNamingTheBuild` (the move is tried from inside the build step)
- `VideoImport_DuringAMove_IsRefusedWithTheMoveMessageAndNeverImports` (async and the sync `Run` the UI, REST and CLI call)
- `BeginMove_WhileAVideoImportRuns_IsRefusedNamingTheImport` (tried after an await, so the hold survives it)
- `Screenshot_DuringAMove_IsRefusedByTheRootHoldAndCreatesNoFolder`

In `RecordingsFolderTests`:
- `RunAsync_PlannedFileWrittenAgainAfterItsDelete_ReportedAsLeftoverNeverSilent` is QA's scenario. A
  planned file is rewritten in the old folder after the mover deleted it.
- `RunAsync_PlannedFileChangedAfterCopy_ListedOnceNotTwice`

Each regression test fails without its fix. I checked this by commenting out the two holds and restoring
`RecordingsMover.cs` from HEAD, keeping the step seams, then rebuilding:

```
Failed RunAsync_PlannedFileWrittenAgainAfterItsDelete_ReportedAsLeftoverNeverSilent  Assert.Contains() Failure: Item not found in collection
Failed BeginMove_WhileAVideoImportRuns_IsRefusedNamingTheImport                      Assert.NotNull() Failure: Value is null
Failed WalkthroughBuild_DuringAMove_IsRefusedWithTheMoveMessageAndNeverBuilds        Assert.Throws() Failure: No exception was thrown
Failed BeginMove_WhileAWalkthroughBuildRuns_IsRefusedNamingTheBuild                  Assert.NotNull() Failure: Value is null
Failed VideoImport_DuringAMove_IsRefusedWithTheMoveMessageAndNeverImports            Assert.Throws() Failure: No exception was thrown
```

Then I restored the fix, and all of them pass. `ListedOnceNotTwice` passes either way: it guards against the
new scan listing a file twice. The take-cut hold has **no unit test**: `TakeRecordingWindow` is a WPF window
that needs a live camera session, and no test harness exists for it. QA can verify it by reading
`TakeRecordingWindow.cs` (`CutOne`, first statement in the `try`).

`ManifestWriterIlTests` pins file-write call sites by method name. The import's `File.Copy` and
`ManifestStore.Replace` moved from `VideoImport::RunAsync` to `VideoImport::ImportAsync`, so the two pins were
renamed. No write was added.

Gate: `dotnet build AgentEyes.sln -c Release` -> Build succeeded, 0 Error(s). `dotnet test AgentEyes.sln -c
Release` -> AgentEyes.Tests 2854 passed, 0 failed, 24 skipped; DesktopApp 58 passed, 0 failed.

### How QA tests it

- Re-run QA's probe (`qa-round3-probe.cs.txt`). It asserts the OLD outcome (zero leftovers), so it must now
  FAIL at `Assert.Empty(result.Leftovers)`, because the rewritten transcript is listed.
- Running app: start Build walkthrough on a long recording, then open Settings -> Storage -> Change. The
  Move window names `walkthrough build (<folder>)` and offers no Move. Do the same during an import: it names
  `video import (<file>)`. While a long move runs, `POST /import` and `POST /screenshot` answer with the
  move sentence, and Build walkthrough in the Library shows "Package error: a recordings-folder move is in
  progress ...".
- Focus-free layers only: REST, UIA and PrintWindow. Never force-foreground the app and synthesize input
  without warning the human. The recording HUD is capture-excluded, so assert recording state through `/status`
  or UIA.

### Known limit, stated (per-process exclusion, unchanged)

The hold is in-process. A separate `agenteyes.exe` started by hand during a move is NOT excluded. That covers
`agenteyes package`, `agenteyes import`, `agenteyes housekeep --apply`, a CLI recording and `agenteyes
compose`. QA round 3 judged this acceptable as a documented limit, and the owner kept it that way on
2026-12-01. Why it does not lose data:
- The mover never deletes a file it cannot show it copied unchanged. A file that changed is kept as a
  leftover, and a new file is kept and listed.
- With the fix above, a CLI writer that rewrites a planned path after its delete is now LISTED as a leftover
  instead of passing silently.

The real fix is a cross-process lock (a named mutex the CLI writers take). That is a separate issue.

I believe this is finished.
