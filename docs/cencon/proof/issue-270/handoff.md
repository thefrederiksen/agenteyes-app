# Issue #270 - Developer handoff to QA

Live names in the recording HUD (trial). Branch `issue-270-live-names`, cut from main 576cdb0.

This note is implementation context for QA, not proof. QA produces the running-app proof itself.

## What changed

New module `src/AgentEyes.Core/LiveNames/`:

| File | What it is |
|------|------------|
| `LiveNamesSettings.cs` | Every tuning value as a named constant (30 s name-finding cadence, 60 s card spacing, 5 visible, 2 pieces to confirm, 12 h look-back, 0.5 s pause / 10 s max piece, base.en). Starting values from #268, not requirements. |
| `PcmTo16kMono.cs` | Converts a capture buffer (mic: 48 kHz 16-bit mono; loopback: device rate 32-bit float, any channel count) to 16 kHz mono floats. Stateful per stream, so nothing is lost at buffer edges. |
| `VadPieceCutter.cs` | Energy VAD on 20 ms frames: a piece starts on voice, ends after 0.5 s of silence, is cut at exactly 10 s, and emits nothing on silence. Pieces with under 0.25 s of voice (clicks) are dropped. |
| `LiveSpeechToText.cs` | `WhisperLiveSpeechToText`: Whisper.net `base.en` (GgmlType.BaseEn), CPU, fetched through `ModelStore`. Reports `downloading` when the model is not cached, then `loading`. |
| `NameCardRules.cs` | The "slow and sparse" rules, pure, with an injected clock: confirmed = known name OR heard in 2 separate pieces; FIFO queue; one new card per 60 s; 5 visible, oldest drops; never twice per recording. |
| `KnownNamesSource.cs` | Recordings started in the previous 12 h (current one excluded), their transcripts, ONE chat call -> name + one line + which meeting. |
| `NameFinder.cs` | The name-finding chat call: new numbered lines, known names, names already shown. Returns name, one line, kind and the line numbers it was heard in. A line number not in the batch is dropped (a model cannot invent a sighting). |
| `LiveNamesController.cs` | Ties it together, owned by `RecordingService`. Capture threads convert, cut and queue; ONE worker transcribes; ONE loop ticks the card queue every 0.5 s and makes the name-finding call (never overlapping; the next waits 30 s after the previous one ends). Also `LiveNamesText.StatusLine`. |
| `LiveNamesLog.cs` | `live-names.json`, written at the stop, only if live names was switched on during that recording. |

Wiring:

- `Audio/AudioCapture.cs`, `Audio/LoopbackCapture.cs`: a `PcmAvailable(byte[], int)` event raised AFTER the buffer is written to the file/stream, plus the buffer's `PcmShape`. No second device is opened; what the recording writes is unchanged.
- `RecordingService.cs`: every in-process mic/loopback capture is tapped (`TapLiveNames`, Windows only); every start calls `BeginLiveNames` (state off, no cards); the stop ends live names in its `finally`, next to the preview taps, so a live-names failure can never fail a stop (`EndLiveNames` logs it and goes no further). `/status` gains `LiveNames`.
- `Packaging/ModelStore.cs`: downloads now go to `<model>.part` and are renamed into place only when complete, and can be cancelled. Turning live names off mid-download must not leave a truncated model that the next call would take for the real one. `IsCached` added.
- `App/HudWindow.cs`: a "Names" toggle next to "Show preview", and a names panel between the pill and the preview (status line, one error line, cards newest first). Drawn from the HUD's existing 200 ms tick, and redrawn only when the state's version changes.
- `App/RestServer.cs`: `POST /live-names/on`, `POST /live-names/off`; both listed in `GET /`.

## Acceptance criteria - what I built and how to test each

Control API: `http://127.0.0.1:7882`. The HUD is capture-excluded, so its state is read through UIA or `/status`, never from a screen grab. Never force-foreground the app and synthesize input without warning the human. UIA and REST work with the window in the background.

**JSON casing.** `/status` serializes with .NET's default naming, like every other field on it, so the block is `LiveNames` with `Enabled`, `State`, `LagSeconds`, `Error`, `Cards[]` (`Name`, `About`, `Source`, `ShownAtSeconds`). PowerShell `ConvertFrom-Json` property access is case-insensitive, so `$s.liveNames.state` works. `live-names.json` is camelCase.

1. **Names toggle on the HUD, off at the start.** UIA: in the window named `Recording HUD`, a Button whose automation Name is `Names`. Its HelpText is `off` at the start of every recording and `on` while on. Not persisted: it is not in config.json.
2. **On + 5 min of a meeting through the speakers -> listening, numeric lag, at least one card; the HUD shows the same cards.**
   `POST /record/start` (audio or video, source `mixed` or `system`), then `POST /live-names/on`, then play a local meeting recording through the default speakers. `GET /status` -> `LiveNames.State` = `listening`, `LiveNames.LagSeconds` a number, `LiveNames.Cards` non-empty (the first card needs about 30 s of text plus a confirmation). HUD over UIA: the Text element with AutomationId `HudNamesStatus` reads `Listening - N.N s behind`; each card is a Text element with AutomationId `HudNameCardName` (Name = the name), with `HudNameCardAbout` and `HudNameCardSource` under it. Compare them to `/status`.
   - Needs a signed-in DevThrottle account (name finding is a chat call). The first turn-on downloads `ggml-baseen.bin` (about 148 MB) into `%LOCALAPPDATA%\AgentEyes\models\`. The status reads `Downloading speech model...` while that runs.
   - Recordings started in the previous 12 h with a transcript supply the known names. With none, every card needs two mentions.
3. **The recording is intact.** `POST /record/stop`. `recording.mp4` (or `audio.wav`) plays; its audio duration (ffprobe) matches `DurationSeconds` in the manifest within 2 s; `transcript.json` is produced by the normal post-recording sequence, as before. Live names only reads buffers the capture already hands to its level meter.
4. **Card rules with a fake clock.** `LiveNamesRulesTests`: `Tick_UnconfirmedSingleMention_IsNotShown`, `Tick_SecondMentionInAnotherPiece_IsShown`, `Tick_KnownNameSingleMention_IsShownWithItsEarlierMeeting`, `Tick_TwoConfirmedWithinAMinute_AreShownSixtySecondsApart`, `Tick_SixthCard_DropsTheOldest`, `Tick_RepeatedName_IsNeverShownTwice` (also `Tick_SameMentionReportedTwice_IsStillOnePieceAndNotShown`).
5. **Known-names window.** `LiveNamesKnownWindowTests`: `SelectWindow_ElevenHoursBefore_IsIncluded`, `SelectWindow_ThirteenHoursBefore_IsExcluded`, `SelectWindow_CurrentRecording_IsExcluded`. On disk: `LiveNamesEarlierTranscriptTests.ReadEarlier_TwelveHourWindow_ReadsOnlyTranscribedRecordingsInsideIt`.
6. **VAD cutter on synthetic audio.** `LiveNamesAudioTests`: `Push_TwentyFiveSecondsOfSpeech_NeverEmitsAPieceOverTenSeconds`, `Push_ToneThenHalfSecondSilenceThenTone_SplitsIntoTwoPieces`, `Push_Silence_EmitsNothing` (plus a shorter pause does not split, clicks are dropped, and odd chunk sizes give the same pieces).
7. **live-names.json written only when used.** After AC2's stop: `live-names.json` in the recording folder with `sessions`, `knownNames`, `pieces[]` (`id, stream (you|them), start, end, text, lag`), `candidates[]` (`name, about, known, knownSource, pieces, firstHeardSeconds, confirmedAtSeconds, shown, shownAtSeconds`), `cards[]`, `errors[]`. A recording where Names was never switched on has no such file. Unit: `LiveNamesControllerTests.TurnOn_ThenSpeech_ShowsConfirmedCardsSlowlyAndWritesTheTrialLog`, `EndRecording_NeverTurnedOn_WritesNoLog`.
8. **Off / stop / discard end the worker; nothing transcribes after.** Log `%LOCALAPPDATA%\AgentEyes\logs\AgentEyes-<date>.log`: the run's last line is `[LiveNames] stopped (turned off|recording stopped|failed): ...`, and no `[LiveNames] piece` line follows it. The worker checks cancellation before logging a piece, and the stopped line is written only once both background tasks have ended. Unit: `TurnOff_EndsTheWorkerAndKeepsTheRecordingsLog` (the model is disposed).
9. **UI never blocks.** The click sets `Starting...` on the status line before calling the service. `TurnOn` only takes a lock and queues two tasks. The credential check (disk + DPAPI), model download and load, earlier-meeting reading and all chat calls run on background tasks. `HudResponsivenessTests` now seeds `ToggleNames` and `RenderNames` into the UI-thread closure and still finds no file write in it.
10. **Failures are one line, logged, and never touch the recording.** Not signed in: `State=failed`, `Error` = `Not signed in to DevThrottle - live names need it to find names. Sign in from the tray menu.` (AgentEyes signed out, then `/live-names/on`). A model download failure gives `failed` with the download error, and turning it on again retries. A failed chat call gives `Name finding failed: ...` while listening carries on, and the next call clears it. A failed earlier-meeting look-up gives `Earlier meetings not used: ...`. The audio-tap callback cannot throw into the capture: an exception there ends the live-names run only. Camera-only recordings capture sound inside ffmpeg, so `on` answers `failed` / `This recording has no live audio to listen to ...`.
11. **Logging, build, test.** Public methods log entry/exit/errors (`[LiveNames]`, `[KnownNamesSource]`, `[NameFinder]`, `[LiveNamesLog]`, `[ModelStore]`, `[WhisperLiveSpeechToText]`). Live text and names are NOT written to the shared log, only counts, timings and lengths. `dotnet build AgentEyes.sln -c Release`: 0 errors. `dotnet test AgentEyes.sln -c Release`: AgentEyes.Tests 2933 total, 2908 passed, 25 skipped (the new one is the opt-in real-model test), 0 failed; DesktopApp 58 passed. The live-names tests passed 5 runs in a row.

Real model, opt-in: `AGENTEYES_WHISPER_TESTS=1 dotnet test tests/AgentEyes.Tests -c Release --filter FullyQualifiedName~LiveNamesWhisper` speaks a sentence with Windows TTS at 48 kHz 16-bit, runs it through `PcmTo16kMono` -> `VadPieceCutter` -> the real `base.en` loaded through `ModelStore`, and checks the words come back. Passed on SOREN_NORTH in 13 s including the model download.

`409` with no recording: `POST /live-names/on` or `/off` while idle -> `{"error":"not recording - live names run only while a recording is running","code":"conflict"}`.

## Self-review (/code-review on PR #271) - what changed because of it

- ACCEPTED, fixed: one badly typed element in a chat answer (a string line number, null, or a non-string name) threw away the whole answer. Elements are now type-checked one at a time, and numeric strings are read. Tests: `ParseResponse_OneBadlyTypedElement_CostsOnlyThatElement`, `ParseResponse_MeetingAsString_IsRead`.
- ACCEPTED, fixed: a failed name-finding call lost its pieces for good. The cursor now advances only on success, so the next call carries them again (capped at the newest 120 pieces). Test: `FindNames_FailedCall_SendsItsPiecesAgainWithTheNextCall`.
- ACCEPTED, fixed: names off and then STOP within a second wrote live-names.json before that run had ended, leaving `offAtSeconds` and `endReason` null. EndRecording now waits (bounded) on the recording's LAST run, not only a running one. Test: `EndRecording_RightAfterTurnOff_WaitsForThatRunBeforeWritingTheLog`.
- ACCEPTED, fixed: off and on during a first model download raced on one `.part` path. Each download now gets its own `.part`.
- ACCEPTED, fixed: the earlier-meetings look-up started before the sign-in check, and could end unobserved. It now starts only after sign-in passes, and a look-up still running at the end is observed and logged.
- ACCEPTED, fixed: "earlier meeting HH:MM" used the culture's time separator. It is now invariant.
- ACCEPTED, fixed: `ReadEarlier` carried on with a null manifest after a failed load, a fallback. It now loads or fails clearly.
- DECLINED, documented: entry/exit logging on the per-buffer and per-tick paths (OnAudio, Snapshot, the converter, cutter and rules). One line per 50 ms buffer would bury the log. The exemption is written on the controller's class doc.
- DECLINED, by design: the try/catch in `RecordingService.EndLiveNames` and the name-finding call. Both are isolation boundaries: the first keeps live names from failing a stop, the second keeps one failed call from ending the run. Each says so in a comment.
- NOT DONE at the time, known limit: speech still inside the VAD cutter when names are switched off or the recording stops was not transcribed. FIXED in Review Gate round 1 (follow-up 3, below).

## Review Gate round 1 (REJECT) - what changed

The verdict is in the issue #270 comments. Fixed here: blocking defect 1 and non-blocking follow-ups 1, 2, 3 and 5. Follow-ups 4, 6 and 7 are issues #274, #275 and #276 and are NOT touched here. All changes are in `src/AgentEyes.Core/LiveNames/LiveNamesController.cs` (plus two constants in `LiveNamesSettings.cs`).

How a run is put together now: `TurnOn` starts one `RunAsync`. It checks sign-in first, then runs three parts: the **worker** (model load + transcription), the **finder** (EVERY chat call of the run, one at a time), and a separate **card ticker**.

| Gate item | What it was | What it is now | Test (fails on the old code, passes now) |
|---|---|---|---|
| Blocking 1 | The finder could send a batch before the known-names look-up had answered, with an empty list. That look-up was a second chat call running alongside, and its late answer was never applied to text already sent. | The finder makes the look-up itself (`EnsureKnownNamesAsync`) and starts name finding only after it has completed or failed. Both calls are made in sequence from one loop, so they never overlap. If the look-up FAILED, the pieces sent without the list are kept (`RecordingState.SentWithoutKnown`) and go again, oldest first, in the first call made once a later run has the list. | `FindNames_KnownNamesAnswerAfterTheFirstFindIsDue_WaitsAndAKnownNameSaidOnceBecomesACard` (the known-names answer is held until 300 ms after the piece is ready, fifteen find intervals. It asserts no find call before the answer, max 1 chat call in flight, and that a known name said ONCE becomes a card). `FindNames_KnownNamesLookupFailed_TextIsSentAgainOnceALaterRunHasTheList` (look-up fails in run 1, then off and on again; the run-1 text is sent again and the card appears). |
| Follow-up 1 | Over 120 waiting pieces, only the newest 120 were sent, and the cursor then jumped to the end. | `TakeBatchLocked` takes the OLDEST pieces up to the cap. The cursor moves only past what was sent. When more is waiting, the next call goes at once, without waiting the 30 s interval. The cap is `LiveNamesSettings.MaxBatchPieces`, and tests can change it through `LiveNamesSeams.MaxBatchPieces`. | `FindNames_BacklogLongerThanOneCall_EveryPieceReachesASuccessfulCall` (cap 2, 5 pieces made during an outage. Every id 1..5 reaches a successful call, no call carries more than 2, the first carries [1,2]). |
| Follow-up 2 | Cards ticked in the finder loop, so a chat call in flight held them back. | `CardTickLoopAsync` ticks the rules on its own steady tick. | `Cards_DueWhileAChatCallIsInFlight_AppearWithoutWaitingForIt` (the second find call never answers. The second card still appears when its minute comes, and the stop then returns in under 5 s because the call is cancelled). |
| Follow-up 3 | The piece the VAD cutter held at off/stop/discard was dropped. | `Run.BeginStop` closes both taps under a per-tap lock and calls `VadPieceCutter.Flush` into the queue. It then completes the queue, so the worker transcribes everything it holds and ends, within `LiveNamesSettings.StopDrainTimeout` (10 s). Discard goes through the same `EndRecording`. | `Stop_SpeechStillInProgress_IsFlushedIntoTheTrialLog(turnOffFirst: false/true)` (1 s of speech with no pause after it. live-names.json holds that piece and its text). |
| Follow-up 5 | A stop that outlived the 15 s wait wrote live-names.json without `endReason`/`offAtSeconds` and without late pieces. | The stop cancels the chat call in flight at once (the finder runs on the run's `Stop` token), so a chat call no longer keeps the run open. The recording stop drains for at most `RecordingStopDrainTimeout` (3 s). A switch-off drains for at most `StopDrainTimeout` (10 s). `EndRecording` waits for EVERY run of the recording (`RecordingState.Runs`), not only the last, for up to `WorkerStopTimeout` (15 s), which is longer than both drains. In the normal case every run has ended inside the wait and the file is written complete. If a run is somehow still going at the end of the wait, NO file is written, and an `[LiveNames] EndRecording: ... live-names.json NOT written` error goes to the app log. It is not written later either: by then the recorder has handed the folder to the post-recording passes, or deleted it on a discard. | `EndRecording_RunStillBusyWhenTheWaitRunsOut_WritesNoLogEarlyOrLate` (transcription held past a 200 ms wait. No file at the return, and still none after the transcription returns). The complete-file case is `TurnOn_ThenSpeech_...`, `TurnOff_...`, `EndRecording_RightAfterTurnOff_...` and the flush tests, which check `endReason` and the last piece. |

| Self-review | A switch-off cancelled the name-finding call for the run's last text, and the next run started at the END of the pieces, so that text was never classified. Two runs' finders could also update the resend list together. | One finder at a time per recording (`RecordingState.FinderGate`). The classification cursor belongs to the recording (`RecordingState.FindCursor`), so the next run starts where the last one stopped. | `FindNames_SwitchedOffBeforeTheTextWasClassified_TheNextRunClassifiesIt` (the call in flight is cancelled by the switch-off. The next run classifies the text and the card appears. At most 1 chat call is in flight across both runs). |

**Mutation evidence (each test was run against code that does not have the fix).** I put back the PR's previous controller (737e620), adding only the three new seam properties as unused stubs so the tests compile. All 7 new tests FAILED, and the 10 earlier controller tests passed: backlog `Assert.All() Failure ... [1, 2, 3, 4, 5]`; flush x2 `Assert.Single() Failure: The collection was empty`; deferred write `Assert.Null() Failure: Value is not null`; known-names wait `Assert.Equal() Failure Expected: 0` (a find call ran before the known names answered); ticking `timed out waiting for the second card during the call`; resend `timed out waiting for the earlier text, sent again with the list`. That old code ignores the new batch cap, so the backlog failure there partly shows the missing setting. I ran a second mutation on the NEW code to cover that: the cursor jumps to the end after a capped batch (the old "drop the rest" behaviour). It fails with `timed out waiting for every piece delivered`.

Mutation for the self-review test: the new code with the next run's cursor moved to the end of the pieces at TurnOn (the old per-run cursor). It fails with `timed out waiting for the previous run's text, classified by this run`. The 7 mutations above were run before this self-review round. The test for follow-up 5 has since been changed to "no file, early or late", and the old code (which returns a path at once) also fails that assertion: `Assert.Null` on the return.

### /code-review on this round, and what I did

- ACCEPTED, fixed: the deferred write could land in a folder the recorder had already handed back (see follow-up 5 above). Removed.
- ACCEPTED, fixed: a flush that throws on the capture's failure path could escape into the capture thread and leave the queue open. `Run.CloseTap` catches and logs per tap. `BeginStop` always completes the queue and arms the deadline (`finally`).
- ACCEPTED, fixed: a 10 s drain on the recording stop delayed the return to idle. The recording stop now drains for 3 s. A switch-off keeps 10 s, because nothing waits on it.
- ACCEPTED, fixed: the next run skipped the previous run's unclassified text, and two finders could race on the resend list (see Self-review row).
- ACCEPTED, fixed: a stop during the model load dropped queued pieces silently. It now logs `stopped while the model was loading - N queued piece(s) not transcribed`.
- ACCEPTED, fixed: the run's two cancellation sources are disposed when it ends.
- ACCEPTED, fixed: the blocking test fake awaited a sync wait on the thread pool. It now awaits a TaskCompletionSource.
- DECLINED, documented: the 300 ms window in the known-names test is wall-clock. The test says in its own comment that a runner too slow to tick inside it could let the old code pass. The mutation run shows it fired.
- NOT FIXED, out of scope: a switch-off and straight back on can run two Whisper models at once. The drain makes the overlap up to 10 s. This is follow-up 4, issue #274.
- NOT TESTED: the flush-failure catch. There is no seam that makes the cutter throw. It was reviewed by reading only.

One test race fixed: `FindNames_FailedCall_SendsItsPiecesAgainWithTheNextCall` read the panel error the moment the fake chat was entered, before the controller had recorded the failure. It failed once in a full-suite run (`String: null`). It now waits for the recorded error.

Gate after these changes: `dotnet build AgentEyes.sln -c Release` gives `Build succeeded.`, `0 Error(s)`. `dotnet test AgentEyes.sln -c Release` gives AgentEyes.Tests `Failed: 0, Passed: 2916, Skipped: 25, Total: 2941` and DesktopApp `Failed: 0, Passed: 58` (final code, after the /code-review round). The live-names tests ran 3 more times in a row: `Passed: 62, Skipped: 1` each time.

**How QA can check these in the running app.** Watch the app log `[LiveNames]` lines. A run now logs `EnsureKnownNamesAsync: ...` BEFORE its first `FindNamesAsync: ...`, and no `FindNamesAsync` line falls between the start and the end of the look-up. On stop or off during speech, look for `tap You: flushed the piece in progress (N.Ns)`, then `Worker: every queued piece transcribed`, then `stopped (...)`. The flushed piece's text is the last entry in live-names.json `pieces`. A card falls due while a call is still running only when that call is slow, which is hard to stage live, so the unit test is the proof for follow-up 2.

**Test trap for QA:** `tests/AgentEyes.Tests/bin/Release/` holds a STALE test assembly on this checkout. `dotnet test tests/AgentEyes.Tests -c Release --no-build` ran that stale assembly and showed the old 54-test count. Run through `AgentEyes.sln`, or from `bin/x64/Release`.

## Smokes worth running

An **api** smoke covering record start, live-names on, 5 minutes of played audio, and stop is the core of AC2/3/7/8. A **gui** (UIA) read of the HUD covers AC1/2. I did not run the app myself. QA decides.

## CenCon impact

- Component map: `docs/cencon/INDEX.md` updated (Core live-names row, HUD row, the two REST routes).
- **Privacy posture, flagged.** Visible and controllable: the feature is off at the start of every recording, is switched on only by a visible toggle (or the loopback API), and its panel lives on the HUD, which is already capture-excluded and can be hidden (#98). New data flows, both owner-decided in the issue:
  1. Live transcript text (about every 30 s) and earlier meetings' transcript text (once per turn-on, up to 48k characters from the last 12 h) go to the DevThrottle chat endpoint on the signed-in account. That is the same provider that already receives every recording's audio for transcription and its transcript for titling.
  2. `live-names.json` holds the live text and the names, and sits in the recording folder beside the recording it came from. It is not written unless the feature was switched on.
  The shared log gets no live text and no names.
- No change to the saved DevThrottle transcript or to anything the recording writes.

## Known limits (from the research, unchanged here)

- Whisper spells names by sound; the known-names list is what fixes spellings (the prompt tells the model to use the known spelling).
- The mic can pick up about 1% echo of the call. A name heard only in that echo still counts as a mention.
- Lag is measured from the moment a piece is cut (0.5 s after speech stops) to its text being ready, the same definition #268 used.

I believe this is finished.
