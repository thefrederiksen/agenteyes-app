# Review Gate - PR #245 (fixes #243) - APPROVE

Gate: a separate review session (CenCon method D7), round 2. PR head reviewed: 87a77f7 on
`issue-243-transcript-guard`, base main ef76bfc. Date: 2026-11-28.

## Verdict

APPROVE. Round 1's finding is closed on every writer path, the fix adds no delete path, and a
transcript the runner cannot read or parse keeps the recording and does not abort the pass. No
finding proves harm.

## Round 1 closure - checked

Round 1: a transcript.json holding only textless segments (what `Transcriber.ToSegments` and
`Package.WriteTranscript` write for silence) counted as usable, so the 7-day tier deleted media and
kept nothing readable.

Now `HousekeepingPlan.IsUsableTranscriptJson` deserializes the file as `List<TranscriptSegment>` with
default System.Text.Json options and requires one segment whose `Text` is not null, empty or
whitespace. `HasUsableTranscript` still requires the manifest to name the file and the file to be on
disk with more than zero bytes. The runner (`Housekeeper.Load` -> `ReadTranscriptHasText`) reads the
manifest-named file once per recording and tells the planner the answer; the planner stays pure.

Every writer path, traced on this head:

- **The on-disk shape has one writer and one shape.** `Package.WriteTranscript` serializes
  `List<TranscriptSegment>` (`StartSeconds`, `EndSeconds`, `Text`, PascalCase, default options) and has
  done so unchanged since the first commit (8b78167). `Transcriber.ToSegments`, `VideoImport` and the
  backlog all go through it. The readers (`RecordingLibrary.ReadTranscript`, `TitleBackfill.ReadSegments`)
  deserialize exactly as the guard does. There is no older transcript.json shape in a real library.
- **Only two places set `Manifest.Transcript`**: `Package.FinalizeManifest` and `VideoImport`, both to
  `"transcript.json"`. Nothing names transcript.txt, a .vtt or an .srt there, so the guard never has to
  parse a non-JSON file. (The `o.Transcript` in `TestPanel.xaml.cs` is a test-outcome string, not a
  manifest.) `Manifest.Transcripts` (the per-language .vtt map) is not consulted by housekeeping.
- **A legacy flat transcript.txt with no transcript.json** (TranscriptStatus FlatTextOnly) has
  `Transcript` unset, so it counts as no transcript and the recording is kept until 365 days. The
  safe direction; noted, not a finding.
- **Shapes the parser rejects**: a JSON object (`{"segments":[...]}`), a bare `null`, a non-string
  `Text`, plain text, `[]`, and `Text: null` all answer not usable. Every one keeps the files.

## No new delete path

The planner diff against main adds two early returns (the whole-recording tier is unchanged and
still runs before the guard) and three pure predicates; it emits no new step kind and no new step.
The runner diff adds the transcript read, the log line for a skip, and a field on `LoadedRecording`.
`Apply` and every `Apply*` method are byte-for-byte what main has.

## Exceptions cannot escape

`ReadTranscriptHasText` wraps the read and parse in `catch (Exception)`, logs a WARN naming the
recording and the error, and answers false. `IsUsableTranscriptJson` catches `JsonException` on its
own as well. Proven live below: a transcript held open with no sharing was reported skipped with the
no-transcript reason, the WARN line was written, and the pass finished with exit 0 over the other
five recordings.

## Ran

- `dotnet build AgentEyes.sln -c Release` on 87a77f7: 0 errors. Again on the merged tree (below): 0 errors.
- `dotnet test tests/AgentEyes.Tests -c Release -p:Platform=x64` filtered to Housekeep, Decay,
  StorageSettings and FrameConversion: 254 passed, 0 failed, on 87a77f7 and again on the merged tree.
  The full suite was not run (it drives the owner's webcam); the Developer ran it (2743 total, 0 failed).
- This branch's CLI, `agenteyes housekeep <scratch> --delete-days 365` (report only), over six
  fabricated 8-day recordings with audio, in the session scratch folder, never the owner's library:

```
  a-good-text-8d            planned  DeleteDerived / DeleteScreenshots / DeletePreservedOriginal / ExpireRecording
  b-locked-text-8d          skipped: no transcript yet - large files kept   (file open with FileShare.None)
  c-object-shape-8d         skipped: no transcript yet - large files kept   ({"segments":[{"text":"hello"}]})
  d-null-text-8d            skipped: no transcript yet - large files kept   (Text: null)
  e-bom-text-8d             planned  (same four steps)                      (UTF-8 BOM, real text)
  f-control-no-transcript   skipped: no transcript yet - large files kept
  [ok] 6 recording(s), 8 action(s), would reclaim 4 MB ... exit 0
  log: [WARN] [Housekeeper] b-locked-text-8d: could not read the transcript transcript.json - ... being used by another process.; treating it as not usable, so its large files are kept
```

- CI on 87a77f7: evidence-identity, linux, macos, windows all green (run 46201538388). The Linux and
  macOS test projects do not build on a Windows host (NU1201), so CI is the proof for them.

## Main moved - merged in by the gate

Main gained #246 (ef76bfc) after this head. `gh pr view 245` reported `DIRTY`: both sides appended a
`<Compile Include>` to `tests/AgentEyes.Tests.Linux/AgentEyes.Tests.Linux.csproj` (this PR's
`HousekeepingTranscriptGuardTests.cs`, #246's `FolderIdentitySymlinkTests.cs`), so `gh pr update-branch`
could not apply. The gate merged origin/main into the PR branch and resolved that one hunk by keeping
both includes, which is the only possible resolution. The Mac csproj auto-merged the same way. No
source file was touched. The merged tree builds and passes the filtered tests above; CI on the merged
head is the gate's condition for the squash-merge.

## Scope

**Read in full:** issue #243; PR #245 description, diff (25 files) and comments; round 1 record
`docs/cencon/reviews/pr-245-gate-round1.md`; `HousekeepingPlan.cs` and `Housekeeper.cs` on the PR
head; `tests/Shared/HousekeepingTranscriptGuardTests.cs`; the non-signature changes to the six existing
test files (fixtures moved to the real transcript shape; one fixture and assertion moved from
transcript.txt to transcript.json, matching the only name the writers use); `Transcriber.cs`,
`Package.WriteTranscript` and `FinalizeManifest`, `VideoImport`, `TranscriptionBacklog`,
`RecordingLibrary.ReadTranscript`, `TitleBackfill.ReadSegments`, `TranscriptSegment` and
`DevThrottleTranscript`; the git history of `WriteTranscript` and `TranscriptSegment`;
`docs/cencon/proof/issue-243/proof.html`, `handoff.md`, `fabricate.py` and the report-only evidence.

**Could not reach:** the real Mac library (the verifier report's description only); a live hosted
transcription reply for silence (the shape is proven from the code and from the test
`IsUsableTranscriptJson_WhatPackageWritesForSilence_IsNotUsable`, which calls the real `ToSegments`).

## Next

Squash-merge to main, close #243 as `flow:done`. The v1.13.0 release (#239) is unblocked by this PR.
Observations carried forward, not findings: untranscribed audio recordings and takes now hold their
media until 365 days, and the footprint ceiling cannot reclaim them; the transcription failures
behind #243 deserve their own issue.
