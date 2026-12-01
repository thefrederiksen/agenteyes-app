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

I believe this is finished.
