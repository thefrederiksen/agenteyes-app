# Issue #243 - Developer handoff to QA

Branch `issue-243-transcript-guard` (cut from main 611284b). Proof report: `proof.html` in this folder;
raw evidence in `evidence/`.

## What changed

- `src/AgentEyes.Core/Housekeeping/HousekeepingPlan.cs`
  - `HasUsableTranscript(manifest, filesOnDisk, transcriptHasText)`: the manifest names a transcript,
    the file is on disk with more than 0 bytes, and the runner found usable text in it.
  - `IsUsableTranscriptJson(json)` (Review Gate round 1): the file parses as a JSON array of
    `TranscriptSegment` (the shape `Package.WriteTranscript` writes) and at least one segment has
    non-whitespace Text. Unparseable, an empty array, or only textless segments are not usable.
  - `HasAudioToTranscribe(manifest)`: the documented "has audio" rule (assumption A1). NO audio only for
    Mode "shot", or a native screen video (Mode "video", not imported, VideoFile "recording.mp4") with
    no Microphone and no AudioFile. Everything else, unknown included, HAS audio.
  - `For(...)` takes a new `transcriptHasText` argument. After the 365-day tier and before every other
    tier: if the large-file age, the preserved-original window, or a half-done PendingExpiry applies,
    and the recording has audio and no usable transcript, it returns no steps and the skip reason
    `no transcript yet - large files kept`. Tier 0 uses the same usable-transcript rule.
- `src/AgentEyes.Core/Housekeeping/Housekeeper.cs`: `Load` reads the manifest-named transcript and
  passes `TranscriptHasText` to the planner; a failed read is logged and counts as not usable. Every
  skipped recording is now logged by name with its reason.
- `tests/Shared/HousekeepingTranscriptGuardTests.cs` (46 cases), linked into the Windows, Linux and Mac
  suites. Existing planner tests pass `transcriptHasText: true` (44 call sites). Round 1: the end-to-end
  fixtures in HousekeeperEndToEndTests, DecayEndToEndTests and StorageSettingsTests now write the real
  transcript shape instead of `{"segments":[]}` or zero-filled bytes, which the stricter rule rightly
  rejects; one assertion follows the fixture's transcript name.

## Review Gate round 1 (PR #245) - decision recorded under Law 11

Record: `docs/cencon/reviews/pr-245-gate-round1.md` (copied verbatim from the gate's worktree).

- **Finding: IsUsableTranscriptText judged bytes, not content. ACCEPTED.** Verified in the source: for a
  silent or muted clip, `Transcriber.ToSegments` returns one segment with empty Text, `Package.WriteTranscript`
  writes it, the manifest names it, and `TranscriptionBacklog.NeedsTranscription` never retries once
  transcript.json exists. That file passed the old rule, so its media would have gone at 7 days with
  nothing readable left: the defect #243 exists to prevent. Fixed as the gate proposed (parse the
  segments, require one with text). The rule test that called `{"segments":[]}` usable is flipped, the
  runner fixtures use the real file shape, and AC3 now includes the empty-segment case (ac3c in the proof).
- Rulings that needed no change: (a) HasAudioToTranscribe; (c) takes and the ceiling keeping untranscribed
  audio until 365 days; (d) AC4 stands.
- origin/main merged in (no rebase, no force push); it brings #241, the macOS fixture fix.

## Acceptance criteria - how to verify

The checks below need no running app and no recording. Use a scratch folder, never
`%USERPROFILE%\Videos\AgentEyes`.

1. `python evidence/fabricate.py <scratch>\lib main` and `python evidence/fabricate.py <scratch>\maclib mac`
2. `agenteyes.exe housekeep <scratch>\lib --delete-days 365` (report only), then add `--apply`.
   - AC1 `ac1-*`: large files gone, transcript.json kept.
   - AC2 `ac2-*`, AC3 `ac3a-*` / `ac3b-*` / `ac3c-*` (silent segment): every file kept; report line `skipped: no transcript yet - large files kept`.
   - AC4 `ac4a-*` (shot): unchanged, which is main's behaviour (see proof note N1). `ac4b-*` (video, no audio): large files gone.
   - AC5 `ac5-*`: folder deleted.
3. AC6: `agenteyes.exe housekeep <scratch>\maclib --delete-days 365` -> `0 action(s)`, all 12 skipped.
4. Log: `%LOCALAPPDATA%\AgentEyes\logs\AgentEyes-<date>.log` has `[Housekeeper] Run: <name> (<n> days) skipped - no transcript yet - large files kept`.
5. AC7: `dotnet build AgentEyes.sln -c Release`, `dotnet test AgentEyes.sln -c Release`; Linux/Mac suites in CI.
   Round 1 gate on Windows: build 0 warnings 0 errors; AgentEyes.Tests 2743 total, 2727 passed, 16 skipped, 0 failed;
   DesktopApp 23 passed.

No smoke is needed (no capture, audio or UI surface). Reminders, should QA drive the app anyway: use the
REST API / UIA / PrintWindow layers, never force-foreground with synthesized input without warning the
owner, and the recording HUD is capture-excluded, so assert it via UIA or `/status`.

## Open points for the Lead / Review Gate

- N1: AC4's wording ("loses its image as before") does not match main, where a Mode "shot" folder is
  kept until 365 days (Review Gate ruling on PR #236). I kept main's behaviour, per the scope line "as now".
- N2: take attempts are never transcribed (#230), so they are now kept by the 7-day tier until 365 days.
- N3: the Linux/Mac suites were not run locally (they cannot build on a Windows host; no SDK in WSL).
  CI on PR #245: linux green (531 tests). macos fails one test, MacForeignFfmpegOptionTests (no fixture for
  CameraMode). That is open issue #238 and it fails the same way on release/v1.13.0. The 37 new tests pass
  on macOS (484 tests against the release branch's 447).

## CenCon impact

No drift in the component map. Privacy posture: unchanged (still visible and controllable). Disk bound:
untranscribed audio recordings now stay full size up to the 365-day tier, and the footprint ceiling can
no longer reclaim them.

I believe this is finished.
