# Issue #235 - Developer handoff to QA

Storage settings: large files deleted after 7 days, whole recording after 365, both settable.
Branch `issue-235-storage-settings`, cut from origin/main 5773e8d.

## What was implemented

Built on the existing Housekeeper (planner decides, runner executes). There is no second cleaner.

**Core (`src/AgentEyes.Core`)**

- `Housekeeping/HousekeepingSettings.cs`: new defaults are `ReportOnly = false`, `KeepVideoDays = 7` (the
  large-file age), `PreservedOriginalDays = 7`, and the new `DeleteRecordingDays = 365`. 0 means never for
  each age. `ClampKeepVideoDays` (the 30-day clamp) is removed. New fields: `CaptureFolders`,
  `ProtectedCaptureFolders`. New `ValidateAges(large, whole)`: whole must be 0 or at least large, and
  neither may be negative.
- `Housekeeping/HousekeepingPlan.cs`:
  - New kind `DeleteRecording`, checked right after the Keep pin. At or past `DeleteRecordingDays`, ONE
    step covers the whole folder. Two lean-to-keep guards: a pending mux or a manifest capture claim makes
    it skip, and the reason is stated.
  - New kind `DeleteLog`: at or past the large-file age every `*.ffmpeg.log` is deleted. Before that age
    the old truncation still applies.
  - `KeeperOf(manifest)`: an AUDIO recording (Mode "audio", no VideoFile) expires its `AudioFile`. A video
    recording's AudioFile is never treated as its keeper.
  - The preserved-original window now treats 0 or less as off.
- `Housekeeping/HousekeepingCapturePlan.cs` (new, pure): plans a deletion only for a TOP-LEVEL file whose
  WHOLE name matches `AgentEyes_yyyy-MM-dd_HHmmss_WxH.png` with a real date, and whose age (taken from the
  name, local time) is at least the large-file age. A folder on the protected list (the Windows
  Screenshots known folder) is refused whatever it holds.
- `Housekeeping/Housekeeper.cs`:
  - `ApplyDeleteRecording` checks again that the manifest still exists, then deletes the folder.
  - `DeleteLog` deletes the log file.
  - Expiry clears `AudioFile` when the audio file was the keeper.
  - `CleanCaptures` runs after the recordings loop (only when the pass did not yield). Report-only
    passes plan; real passes delete.
- `Housekeeping/HousekeepingReport.cs`: new `Captures` list, counted in every total.
- `Housekeeping/HousekeepingFootprint.cs` (new, read-only): the Storage tab's disk-use split. It is never
  used to decide a deletion.
- `CaptureService.cs`: the default save folder is now `Pictures\AgentEyes` (`DefaultSaveFolder()`).
  `ScreenshotsKnownFolder()` stays, now as the folder that is never cleaned.
- `AppDataPaths.cs`: new `Pictures` property, redirected in a test host. `RedirectForThisProcess` takes an
  optional `pictures` argument that defaults to a sibling of the Videos stand-in, so no test can resolve
  the real Pictures folder. This is pinned in `TestIsolationTests`.
- `RepairService.RunHousekeepingNowAsync(trigger, settingsOverride)`: the Storage tab runs with the values
  on screen. The report now carries the REAL trigger. Before this fix every on-demand pass said
  "repair-pass", a pre-existing defect the proof harness found; a regression test now covers it.
- CLI `housekeep`: `--days N` is the large-file age (originals and expiry together), `--keep-video-days N`
  is the expiry alone (no clamp), and `--delete-days N` is new. It validates with `ValidateAges`, and is
  still report-only unless `--apply` is given.

**App (`src/AgentEyes.App`)**

- `SettingsDialog.cs`: a new **Storage** tab, ordered General, Storage, Account, Plugins. It holds:
  - the checkbox (housekeeping Enabled), the two day fields, the Keep line;
  - disk use (large vs text, measured off the UI thread) and a "Last clean-up ...: reclaimed X MB" line;
  - Preview (a report-only pass) and Clean up now (a real pass, after a Yes/No confirmation);
  - a read-only result box that lists every planned or done action.

  On OK, the ages are validated before anything is applied. An invalid pair shows a message and saves
  nothing. AutomationIds: `StorageAutoCleanup`, `StorageLargeFileDays`, `StorageDeleteRecordingDays`,
  `StorageKeepNote`, `StorageDiskUse`, `StorageLastCleanup`, `StoragePreview`, `StorageCleanNow`,
  `StorageResult`.
- `Config.cs`:
  - New defaults are 7 days, 365 days and ReportOnly false. `HousekeepingPreservedOriginalDays` is gone:
    one age drives every large file, and an old config's value is ignored.
  - `HousekeepingSettings()` fills in the capture folders: the dedicated folder always, plus a custom
    folder when one is set. The protected folder is the Screenshots known folder.
  - `MigrateHousekeepingDefaults()` runs once per config and judges each value on its own: 30 days
    becomes 7, ReportOnly true becomes false, and anything else is kept. It stamps
    `HousekeepingDefaultsVersion = 1`, `Load()` writes the stamp back, and the change is logged. A fresh
    config is stamped at creation.
- `RestServer.cs`: `GET /housekeeping` adds `largeFileDays`, `deleteRecordingDays`, `keepVideoDays`,
  `captureFolders` and `protectedCaptureFolders`. New `POST /housekeeping/preview` (a report-only pass).
  `/capture-info` reports the new default.
- `MainWindow`: passes the repair service into Settings. The Capture tab's default-folder text is updated.

## Acceptance criteria - how to test each

The proof harness `docs/cencon/proof/issue-235/harness/` (NOT product code, not in the sln) runs the REAL
SettingsDialog, Config, RepairService, Housekeeper and RestServer. Before anything resolves a path it
redirects LocalAppData, Videos AND Pictures into a scratch folder. It never calls `Application.Run`, so
App.OnStartup (tray, single instance, port 7882, repair timer) never runs. It drives the dialog through UIA
Invoke peers and renders PNGs with RenderTargetBitmap. Run it:

```
dotnet build docs/cencon/proof/issue-235/harness/StorageHarness.csproj -c Release
docs/cencon/proof/issue-235/harness/bin/Release/net8.0-windows10.0.19041.0/AgentEyes.Tests.exe <scratch-dir> 7893
```

Its last line is `RESULT: all checks PASS` with exit code 0. The output from my run is in
`evidence/` (harness.txt, the PNGs, the listings and the JSON).

| AC | Implemented by | How to verify |
|----|----------------|---------------|
| AC1 | Storage tab, defaults 7 / 365 / checked | harness "AC1", `evidence/ac1-storage-tab-defaults.png` |
| AC2 | OnOk saves both ages; `/housekeeping` fields | harness "AC2", `ac2-storage-tab-10-400.png`, `ac2-get-housekeeping.json` |
| AC3 | TryReadAges + ValidateAges before any apply | harness "AC3" (reads the message box text, checks config unchanged), `ac3-...png`; unit `ValidateAges_*` |
| AC4 | ExpireRecording + DeletePreservedOriginal + DeleteLog at 7 d; audio keeper | harness listings, `Run_Defaults_AppliesBothTiersAndSparesKeep`, `Plan_AtOrPastTheLargeFileAge_*` |
| AC5 | age < 7 plans nothing large | `Plan_SixDaysOld_TouchesNoLargeFile`, harness |
| AC6 | DeleteRecording at >= 365 | `Plan_364DaysOld_*`, `Plan_AtOrPastTheWholeRecordingAge_*` (365, 366), harness |
| AC7 | Keep checked first | `Plan_KeepRecording_IsUntouchedByBothTiers` (8, 400), harness |
| AC8 | `CaptureService.DefaultSaveFolder()` | `ResolveSaveFolder_NoOverride_IsTheDedicatedPicturesAgentEyesFolder`, harness `/capture-info` |
| AC9 | HousekeepingCapturePlan | `CapturePlan_*`, `TryParseCapture_*`, `Run_Captures_DeletesOnlyOldAgentEyesFilesInTheDedicatedFolder`, harness |
| AC10 | Preview / Clean up now buttons | harness "AC10" (listing unchanged after Preview; Yes on the confirm; "Last clean-up ...: reclaimed 119.3 MB"), `ac10-*.png/txt/json` |
| AC11 | MigrateHousekeepingDefaults | `FromJson_*` tests, harness "AC11" (log line in `harness.txt`) |
| AC12 | gate | see below |

Gate on the branch head (Windows): `dotnet build AgentEyes.sln -c Release` gives 0 errors.
`dotnet test AgentEyes.sln -c Release` gives AgentEyes.Tests 2645 passed, 16 skipped (opt-in), 0 failed,
plus AgentEyes.Tests.DesktopApp 23 passed.

## For QA - cautions

- **Do NOT launch the real AgentEyesApp.exe from this branch on this machine.** It would load the owner's
  real config (and upgrade it) and run a real cleanup over `%USERPROFILE%\Videos\AgentEyes`. It would
  also collide with the running instance on port 7882. Use the harness, or fabricated recordings in a temp
  folder with `agenteyes housekeep <tempRoot> [--apply]`. Never run `--apply` against the real root.
- The focus-free layers are REST, UIA and PrintWindow. The harness shows the dialog off-screen and never
  activates it. Never force the app to the foreground and synthesize input without warning the human.
- No heavy smoke is needed: no capture, audio or ffmpeg path changed. The housekeeping tests use plain
  bytes, not real media.

## Not proven here (for the Delivery Lead)

- The installed app against the owner's REAL library: the upgrade of his real config, and the first
  real cleanup of his 192 recordings. That is the Delivery Lead's step, per the mission.
- A capture actually taken through the Capture tab landing in `Pictures\AgentEyes`. The harness proves the
  resolved folder and `/capture-info`, not a real screen grab.
- The macOS and Linux test projects were not run on this machine; CI runs them. `AppDataPaths.Pictures`
  uses the DoNotVerify overload there.

## Judgment calls (flagged)

- Recordings with no transcript lose their large files at 7 days too. That matches the existing expiry,
  which never required a transcript, and the owner's "after 7 days only the small files stay".
- The whole-recording delete leans to keep on a pending mux or a leftover capture claim, and says so in
  the report.
- The capture cleanup covers the dedicated `Pictures\AgentEyes` always, plus a custom capture folder if
  one is set (A2). It refuses the Screenshots known folder even when it is configured as the custom folder.
- Preview and Clean up now run even when "Automatically clean up" is unchecked, because a button press is
  an explicit request. Clean up now asks Yes/No first.

CenCon impact: none to the method. One new evidence-harness pattern: Pictures redirection now exists in
`AppDataPaths` for test hosts.

I believe this is finished.

## Review Gate round 1 (Codex, REVIEW-236) and QA notes - fixes

Every finding was fixed and has a regression test in `StorageSettingsTests`. A negative control showed
the ceiling test fails without its fix.

1. **Ceiling vs the whole-recording delete** (QA note 1, review #1). `HousekeepingPlan.For` takes
   `trueAgeDays`, and the whole-recording tier keys on the real age only. With equal 30 / 30 ages, the
   ceiling now takes a 10-day recording's large files and keeps its transcript.
2. **`CaptureOwner` is provenance** (review #2). The planner no longer consults it, so a stopped 366-day
   recording that still carries `CaptureOwner` is deleted.
3. **Unreadable config** (review #3). `Config.LoadFrom` copies an unreadable existing `config.json` to
   `config.json.unreadable-<stamp>`, logs an error, and returns a config with automatic clean-up OFF. Only
   a missing file gets the fresh defaults.
4. **Re-validation at delete time** (review #4). `ApplyDeleteRecording` does all of these before deleting:
   - claims the directory (`RecordingWorkset`) and holds the claim across the delete;
   - refuses a live or undetermined capture lock (`CaptureLock.Inspect`);
   - re-reads the manifest and requires Keep false, no `PendingMux`, and a real age still past the
     whole-recording age.

   The `BeforeDeleteRecordingValidates` test seam proves each refusal: Keep, mux, capture lock and work
   claim.
5. **DST** (review #5). Capture age is measured in UTC, using the time zone. A skipped spring-forward time
   is never deleted, and a repeated autumn time takes the later instant. Tested with Eastern time across
   8 March and 1 November 2026.
6. **No recordings root** (review #6). It now counts as zero recordings, and the capture pass still runs,
   in both report-only and real passes.
7. **Folder identity** (review #7). `FolderIdentity.Resolve` uses `GetFinalPathNameByHandle` on Windows. A
   junction to the protected folder is refused, and an unresolvable folder is refused (fail closed).
   Tested with a real `mklink /J` junction.
8. **Screenshots taken during a recording** (review #8). The new step `DeleteScreenshots` runs at the
   large-file age and covers only `shots/region_WxH.png`, `shots/region_XxY_WxH.png` and
   `shots/monitorN_full.png`. The walkthrough image becomes a note and the manifest Shots/Files entries go
   first. Any other image is kept. This supersedes #59's "hand-taken shots survive", and
   `DecayEndToEndTests` was updated to match.
   - Consequence to flag: a SHOT-mode recording past 7 days is left as just its manifest.
9. **Misplaced doc summary in RestServer** (QA note 2). Fixed.

Gate after these fixes: build 0 errors; AgentEyes.Tests 2672 passed, 16 skipped, 0 failed; DesktopApp 23
passed; harness 52/52 PASS.

## Review Gate round 2 - fixes

1. **Screenshots (blocker 1).** The large-file tier deletes MARKER screenshots: entries of manifest
   `Shots` named `shots/MMmSSs.png` (`Timecodes.FileName`) that are on disk.
   - The `region_*`/`monitorN_full` match is gone, and a Mode "shot" folder is never touched by the
     large-file tier (only the 365-day tier removes it), so no husk.
   - Page and manifest are retired before the files are deleted. An unknown image is kept, and so is a
     marker-shaped file that is not in `Shots`.
   - `DecayEndToEndTests` is back to main's version.
2. **Imports (blocker 2).** New `Manifest.ImportedUtc`, set by `agenteyes import`. `Housekeeper.AgeBasisUtc`
   ages an import from it, or for an older import from its manifest.json's creation time, never from the
   source file's date.
3. **Evidence identity (blocker 3).** The QA evidence was scrubbed, so `check-proof-identity.py` reports no
   hit in tracked files. The macOS job's `MacForeignFfmpegOptionTests` failure is on main and not touched
   here.
4. **Config (should-fix 4).**
   - A locked or unreadable config.json is left byte-identical. Clean-up is OFF in memory and every save
     is refused until restart.
   - A parse failure is persisted as clean-up OFF only when the copy aside succeeded.
   - The error is shown at the top of the Storage tab.
5. **Atomic delete (should-fix 5).** The folder is renamed to `<name>.agenteyes-deleting` before it is
   deleted.
   - A file in use refuses with nothing removed.
   - An interrupted delete is finished on the next pass, matching only that exact suffix.
6. **Capture folders (should-fix 6).**
   - The Storage tab lists the swept folders.
   - The Capture tab says a custom folder is swept.
   - Every capture folder appears in the report, even when there is nothing to delete.
7. **Legacy preserved-original days (should-fix 7).** The upgrade drops the value, logs it and shows a note
   in the Storage tab.
8. **Nits 8-11.**
   - The CLI deletes whole recordings only with `--delete-days`.
   - The API preview runs even with clean-up off, like the dialog's.
   - The on-demand settings are resolved off the UI thread.
   - An invalid age pair in config.json turns clean-up OFF on load.
9. **Nit 12** (a WAV kept when transcription never succeeds) is out of scope and left for its own issue.

Gate: build 0 errors; AgentEyes.Tests 2681 passed, 16 skipped, 0 failed; DesktopApp 23 passed; harness
all PASS.
