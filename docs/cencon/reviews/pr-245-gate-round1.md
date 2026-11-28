# Review Gate - PR #245 (fixes #243) - REQUEST CHANGES

Gate: a separate review session (CenCon method D7). PR head reviewed: 85d87b7 on
`issue-243-transcript-guard`, base main 611284b. Date: 2026-11-28.

## Verdict

REQUEST CHANGES. One finding, proven by running this branch's CLI. Everything else the Developer
flagged is ruled on below and needs no change.

## Finding 1 - a transcript with no text counts as usable, so the 7-day tier still deletes media and keeps nothing readable

**What breaks.** `HousekeepingPlan.IsUsableTranscriptText` is `!string.IsNullOrWhiteSpace(text)`.
It judges the BYTES of transcript.json, not whether the transcript says anything. The pipeline can
and does write a manifest-named transcript.json that is valid, non-blank JSON with no readable text:

1. `DevThrottleClient.ParseTranscriptionResponse` turns a hosted Whisper reply of
   `{"text":"","segments":[]}` (what Whisper returns for silence, a muted microphone, or the wrong
   device) into text `""` and `Segments = null` (an empty `segments[]` is treated as absent, line 390).
2. `BatchTranscription.TranscribeAsync` joins the chunk texts and does not throw on an empty result
   (line 90).
3. `Transcriber.ToSegments` returns ONE segment carrying `result.Text`, i.e. `""`, whenever
   `Segments` is null or empty (Transcriber.cs 59-62). `segments.Count` is therefore never 0.
4. `Package.Run` writes it unconditionally: `WriteTranscript(dir, segments)` (Package.cs 191) ->
   transcript.json = `[{"StartSeconds":0,"EndSeconds":N,"Text":""}]`, transcript.txt = `[00:00] `,
   transcript.en.vtt = a header and an empty cue. `FinalizeManifest` then sets
   `m.Transcript = "transcript.json"` (Package.cs 275).
5. `TranscriptionBacklog.NeedsTranscription` returns false as soon as transcript.json exists
   (line 85), so this recording is never transcribed again. The state is permanent.
6. Seven days later `HasUsableTranscript` sees: named in the manifest, on disk, 79 bytes, not
   whitespace -> usable. `HasAudioToTranscribe` is true (Microphone set). The guard does not fire.
   The expire tail, the preserved-original window and Tier 0 all run.

**Proof (this branch's CLI, built from this worktree, scratch folder, never the owner's library).**
Fixture: an 8-day Mode "video" recording, Microphone set, transcript.json exactly as step 4 writes
it, plus a control recording identical except with no transcript file and no Transcript field.

```
==== REPORT ONLY
  b-audio-empty-text-transcript-8d  (8d)
      planned  DeleteDerived            audio_16k.wav (0.3 MB) -> reclaimed 0.3 MB
      planned  DeleteScreenshots        shots (0.0 MB) -> reclaimed 0.0 MB
      planned  DeletePreservedOriginal  system.original.wav (0.7 MB) -> reclaimed 0.7 MB
      planned  ExpireRecording          recording.mp4 (0.9 MB) -> reclaimed 0.9 MB
  control-audio-no-transcript-8d  (8d)
      skipped: no transcript yet - large files kept
==== APPLY  (same four steps, all "done")
==== AFTER
b-audio-empty-text-transcript-8d/manifest.json 1346
b-audio-empty-text-transcript-8d/thumb.jpg 500
b-audio-empty-text-transcript-8d/transcript.en.vtt 39
b-audio-empty-text-transcript-8d/transcript.json 79
b-audio-empty-text-transcript-8d/transcript.txt 10
control-audio-no-transcript-8d/  (all 6 files unchanged)
==== transcript.json left behind
[ { "StartSeconds": 0, "EndSeconds": 14.2, "Text": "" } ]
```

The control proves the guard in this binary is live; the fixture proves it does not cover this case.

**Why it is a defect of THIS fix, not only of main.** The issue's title is "must never delete a
recording's video when it has no transcript", and AC3 already rules that a whitespace-only file is
"no transcript". A JSON array holding one segment with empty text is the same thing in a different
serialization. The gate brief for this PR is: the fix must never delete a recording's audio or video
when no usable transcript exists, unless the 365-day tier applies. A silent or muted-mic recording
is the ordinary way a user ends up here, and the first v1.13.0 pass would take its video for good.
The Developer flagged this as open point (b), and the new test
`IsUsableTranscriptText_Rule("{\"segments\":[]}", true)` codifies the wrong answer.

**What the fix must do (a rule, not code - the gate does not write code).** "Usable" must mean the
transcript SAYS something: parse the manifest-named file as the list of segments the pipeline writes
(`List<TranscriptSegment>`, as `RecordingLibrary.ReadTranscript` already reads it) and require at
least one segment whose `Text` is not empty or whitespace. A file that does not parse, is not a
list, is an empty list, or has only empty-text segments is NOT usable - the direction that keeps.
Regression tests to add or flip: `[]`, `[{"Text":""}]`, `[{"Text":"  "}]` -> kept with the
no-transcript reason; the real shape with text -> expires. The runner fixtures in
`HousekeepingTranscriptGuardTests` currently use `{"segments":[{"text":"hello"}]}`, which is not the
shape the pipeline writes; they should use the real one so the test exercises the real parser.
Assumption A2 in the issue should be amended to match. (Whether `Package` should also stop
recording `Transcript` for a textless result is a pipeline question and out of this issue's scope;
housekeeping must defend itself regardless.)

## Rulings on the Developer's other open points - no change needed

**(a) `HasAudioToTranscribe`.** No path classes a recording with audio as no-audio. I traced every
manifest writer: `RecordingService.StartAudio` (Mode "audio": always has audio by mode; Microphone is
set for mic, system and mixed, and `None` is refused), `StartVideo` (Microphone is set for mic,
system and mixed and null only for `None`; the mic name comes from `DeviceResolver.ResolveName`,
which throws rather than returning null, on every platform), `StartCamera` (Mode
"camera-mic-no-screen": has audio by mode), the CLI `record video` (Microphone null only when there
is neither mic nor loopback) and `record audio`, `VideoImport` (Imported = true),
`Package.SynthesizeManifest` (VideoFile "../x.mp4"), `RecoveryManifest` (copies Mode and
Microphone), and `SelfTest` (Mode "audio"). `Microphone` has been in the manifest since the first
commit (8b78167), so no older manifest lacks it. Unknown modes land on has-audio. Correct.

**(c) Takes and the footprint ceiling.** Intended safe side, not harm. A take is never transcribed
(`TranscriptionBacklog` line 92), so it is now held until 365 days; the ceiling can no longer
reclaim an untranscribed audio recording's large files. Both follow from the owner's ruling that
media is never taken while nothing readable exists. The cost is a weaker disk bound until the
transcription failures behind #243 are fixed (out of scope there); that deserves its own issue, not
a change here.

**(d) AC4.** The Developer's reading stands. On main a Mode "shot" folder's image goes only with the
365-day tier (Review Gate ruling on PR #236); the issue's "loses its image as before" is wrong about
"before", and the scope line "cleaned at 7 days as now" is what the Developer implemented. A no-audio
screen video still expires at 7 days (proved in the Developer's AC4b and in the test
`Run_VideoWithNoAudio_8Days_LosesLargeFiles`).

**Observation, not a finding.** A pre-#243 expiry left half done (PendingExpiry set, VideoFile
already nulled) is now held forever with its PendingExpiry, even for a no-audio video, because
`HasAudioToTranscribe` no longer sees VideoFile "recording.mp4". Safe direction; nothing is lost.

## Scope

**Read in full:** issue #243; PR #245 description and diff (21 files); `HousekeepingPlan.cs` and
`Housekeeper.cs` on the PR head; `tests/Shared/HousekeepingTranscriptGuardTests.cs`; the diff of the
four existing test files (signature change only, `transcriptHasText: true` at 44 call sites, no
outcome changed); `docs/cencon/proof/issue-243/proof.html`, `handoff.md`, and the evidence files;
`Manifest.cs` (fields); every writer of `Mode`/`Microphone`/`VideoFile`/`Transcript`
(`RecordingService`, `Commands`, `Package`, `VideoImport`, `RecoveryManifest`, `SelfTest`);
`Transcriber.cs`, `DevThrottleClient.TranscribeAsync`/`ParseTranscriptionResponse`,
`BatchTranscription` (text join), `TranscriptionBacklog` (done test, take exclusion),
`RecordingLibrary.ReadTranscript` (on-disk shape).

**Ran:** `dotnet build src/AgentEyes.Core/AgentEyes.Core.csproj -c Release` (0 errors) in this
worktree, and the housekeep report-only and `--apply` passes above against a scratch folder. I did
not re-run the test suites: the Implementation Lead ran the filtered housekeeping tests (184/184)
and the Developer the full Windows gate (2734 total, 0 failed). CI on head 85d87b7 is windows, linux
and evidence-identity green; macos fails ONLY on
`MacForeignFfmpegOptionTests.NoForeignFfmpegOptionInAnyAvfoundationArgumentList` (run
46198001363), which is #238, fixed on main by the merged PR #241. The next push needs
`gh pr update-branch 245` (or a rebase) so macos goes green.

**Could not reach:** the real Mac library (I have only the verifier report's description, as the
Developer did); a live hosted-transcription reply for silence (the empty-text path is proven from
the code at each step and from the file shape consumers read, not from a network call).

## Next

Developer: fix Finding 1, flip and add the tests named above, extend the AC3 proof with the
textless-JSON case, update the branch onto main, then back through QA (`flow:qa-failed` ->
`flow:ready-qa` -> `flow:ready-gate`). The rest of the PR is sound and needs no rework.
