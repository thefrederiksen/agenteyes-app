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
- NOT DONE, known limit: speech still inside the VAD cutter when names are switched off or the recording stops (under 0.5 s past the last word, up to 10 s of speech) is not transcribed.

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
