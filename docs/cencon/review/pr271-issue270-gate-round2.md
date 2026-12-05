APPROVE-WITH-FOLLOWUPS

# PR #271 / issue #270 - Review Gate round 2

Reviewed branch `issue-270-live-names` at `cd34d99` (product code at `9870fd3`) against `origin/main` (`576cdb0`).
Round 1 rejected `737e620`. This pass re-read the controller, the card rules, the known-names window, the VAD cutter, the PCM tap, the HUD toggle, the stop path, and the new tests.
Product code has not moved since QA round 2 (`9870fd3`); `cd34d99` adds only the proof report.
Re-ran `dotnet test AgentEyes.sln -c Release`: AgentEyes.Tests Failed 0, Passed 2916, Skipped 25; DesktopApp Failed 0, Passed 58. Did not re-run the audible recording. QA round 2 did, on this product code.

## Blocking defects

None.

## Round 1, confirmed fixed

### Blocking defect 1. No name-finding call before known names, and text sent without the list is sent again

`FinderLoopAsync` holds `RecordingState.FinderGate` and awaits `EnsureKnownNamesAsync` before the find loop (`LiveNamesController.cs:452-457`). The known-names chat call and every name-finding call are awaits in that one loop, so they do not overlap. A second run waits on the same gate (`LiveNamesController.cs:497` releases it only after the first loop has left). A failed look-up leaves `Known` null; `CommitBatchLocked` keeps those pieces on `SentWithoutKnown` (`LiveNamesController.cs:555-563`) and the next run that gets a list sends them oldest first (`LiveNamesController.cs:531-538`).

`FindNames_KnownNamesAnswerAfterTheFirstFindIsDue_WaitsAndAKnownNameSaidOnceBecomesACard` holds the known-names answer past the find interval and checks that no find ran, that one chat call was in flight, and that one mention of a known name becomes a card. `FindNames_KnownNamesLookupFailed_TextIsSentAgainOnceALaterRunHasTheList` and `FindNames_SwitchedOffBeforeTheTextWasClassified_TheNextRunClassifiesIt` cover the failed look-up and a call cancelled by switch-off.

### Follow-up 1. A long backlog is no longer dropped

`TakeBatchLocked` (`LiveNamesController.cs:521-551`) takes the oldest pieces up to `MaxBatchPieces` and sets `More` when anything remains. `CommitBatchLocked` moves `FindCursor` only to `NewCursor`, the first piece not sent. A success with `More` starts the next call without waiting the interval (`LiveNamesController.cs:476-485`). `FindNames_BacklogLongerThanOneCall_EveryPieceReachesASuccessfulCall` uses a cap of 2 and checks that pieces 1..5 each reach a successful call, oldest first.

### Follow-up 2. Cards tick while a chat call is in flight

`CardTickLoopAsync` (`LiveNamesController.cs:664-691`) calls `Rules.Tick` on its own delay. The finder does not tick. The tick takes the controller lock only around `Tick`; the chat call is awaited outside that lock (`LiveNamesController.cs:574-576` and `593`). `Cards_DueWhileAChatCallIsInFlight_AppearWithoutWaitingForIt` leaves the second find unanswered and still sees the second card when the clock crosses a minute. The stop in that test returns in under 5 s because `BeginStop` cancels the run token.

### Follow-up 3. The in-progress piece is flushed

`BeginStop` (`LiveNamesController.cs:875-889`) cancels the run, then `CloseTap` (`LiveNamesController.cs:898-915`) calls `VadPieceCutter.Flush` under the tap lock and enqueues the piece before the queue is completed. The same path runs for switch-off, stop, and discard (`RecordingStop.Discard` calls `Stop`, whose finally calls `EndLiveNames`). A flush that throws is caught per tap, so it cannot escape into the capture thread. `Stop_SpeechStillInProgress_IsFlushedIntoTheTrialLog` covers stop and switch-off.

The recording stop arms a 3 s drain (`LiveNamesSettings.cs:88`) and a switch-off arms 10 s (`LiveNamesSettings.cs:80`). On the machine this was measured on, a stop during a find flushed two pieces and wrote the log 1.47 s after the stop began (QA round 2). The 3 s bound is what keeps a backlog from holding the return to idle; it is not a new drop of the piece the cutter was holding.

### Follow-up 5. The trial log is not written early, and not written late

`BeginStop` cancels the chat call immediately (`LiveNamesController.cs:878`). `EndRecording` waits for every run of the recording (`LiveNamesController.cs:190-195`), up to 15 s (`LiveNamesSettings.cs:96`). `OnRunEnded` sets `endReason` and `offAtSeconds` before it signals `Ended` (`LiveNamesController.cs:738-756`), and the worker has finished adding pieces before that signal. The snapshot is taken after the wait (`LiveNamesController.cs:216-226`). If a run is still going, the method logs an error and returns without a file (`LiveNamesController.cs:207-214`), and nothing writes one later. `EndRecording_RunStillBusyWhenTheWaitRunsOut_WritesNoLogEarlyOrLate` locks that in.

## New-defect check

Threading. Capture threads take only the per-stream tap lock (`LiveNamesController.cs:856-867`). The worker, finder, and ticker take the controller lock in short sections and never take a tap lock. `CloseTap` takes the tap lock and does not take the controller lock. `EndRecording` does not hold either lock while it waits (`LiveNamesController.cs:195`). `Stop` drops the service lock before it flushes writers (`RecordingService.cs:1115-1132`) and calls `EndLiveNames` only after that flush, still outside the service lock (`RecordingService.cs:1344-1375`). The tray starts the stop on a background task (`TrayHost.cs:330-333`). No lock cycle and no wait that can stick.

The recording. Both captures write the buffer, then raise `PcmAvailable` (`AudioCapture.cs:101-102`, `LoopbackCapture.cs:150-163`). The converter only reads (`PcmTo16kMono.cs:97-114`). While names are off, `OnAudio` returns on a null run (`LiveNamesController.cs:333-334`). The raw save finishes before `EndLiveNames` waits, so the live-names drain does not hold the bytes.

Chat calls. One loop per recording, and `FinderGate` keeps a second run out until the first loop's `finally` runs. `PostChatAsync` passes the run token through (`LiveNamesController.cs:84-88`, `DevThrottleClient.cs:243-268`). A caller cancellation is not retried (`ChatRetryPolicy.cs:116-118`). After a stop, the token is already cancelled, so a look-up that returns late does not start another HTTP call.

live-names.json. On the path that returns a path, every run has ended, so the file has `endReason`, `offAtSeconds`, and the pieces the worker finished, including a piece flushed before the queue was completed.

## Already filed - not new follow-ups

Do not file these again:

- #274: a switch-off and straight back on can load a second model before the first is disposed.
- #275: a piece with under 0.25 s of voiced audio is dropped (`VadPieceCutter.cs:139-147`).
- #276: `NameCardRules.Key` (`NameCardRules.cs:183-194`) folds only case and edge punctuation.
- #272: audio 2-3 s shorter than the video. Pre-existing. QA round 2 measured the same gap with Names never on. Not this PR.

## Follow-ups (not blocking)

### 1. The earlier-transcript read ignores cancellation, so a stop during it writes no trial log

`EnsureKnownNamesAsync` runs `EarlierTranscripts` on `Task.Run` (`LiveNamesController.cs:629`). The token does not interrupt `KnownNamesSource.ReadEarlier` (`KnownNamesSource.cs:86-106`), which loads manifests and transcripts synchronously. `WhisperFactory.FromPath` (`LiveSpeechToText.cs:48`) is the same kind of wait: it sits after the download and does not take the token. `EndRecording` then hits `LiveNamesController.cs:207-214` and leaves no `live-names.json`.

Failure scenario: Names is on, and the look-up is reading an earlier transcript that is still online-only. The owner stops. The capture is already flushed, so the recording is intact, and the stop returns at 15 s. No `live-names.json` is written. The only notice is an ERROR line in the app log; the HUD has already left the recording. When the read later returns, the run token is already cancelled, so `PostChatAsync` does not start a second chat call (`DevThrottleClient.cs:260-268`).

## Checked and holding

- Card rules, the 12 h window, the VAD cutter apart from #275, the PCM tap, the HUD "Starting..." text before `TurnOn` (`HudWindow.cs:550-561`), the unique model `.part` (`ModelStore.cs:48-70`), and a failed find leaving the cursor where it was (`LiveNamesController.cs:481-483`). Round 1 checked these; this round's diff does not undo them.
- macOS and Linux are out of scope for the issue. The tap is compiled only on Windows (`RecordingService.cs:333-336`).
