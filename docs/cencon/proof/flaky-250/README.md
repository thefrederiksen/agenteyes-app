# Proof - issue #250: the Housekeeper delete seam is scoped to the pass it was handed to

Branch `flaky-250-housekeeper-seam`, cut from origin/main 1043af7. Run on SOREN_NORTH (Windows 11,
.NET SDK building net8.0), 2026-11-28.

## The cause, with evidence

`Housekeeper.BeforeDeleteRecordingValidates` was an `internal static Action<string>?` field. It was
invoked by `ApplyDeleteRecording` in EVERY pass in the process, for every directory a whole-recording
delete reached. `StorageSettingsTests.RunWithSeam` set it to delegates that change whatever directory
they are handed (`m.Keep = true`, `m.PendingMux = ...`, a capture lock, a work claim) for the length
of one `Housekeeper.Run`. Neither `StorageSettingsTests` nor `HousekeepingTranscriptGuardTests` is in a
collection, so xUnit runs them in parallel. If the guard test's whole-recording delete reaches the
seam while a `StorageSettingsTests` pass holds it, the seam marks the guard test's recording Keep (or
gives it a pending mux), the delete is refused, and `Assert.False(Directory.Exists(dir))` at
tests/Shared/HousekeepingTranscriptGuardTests.cs:388 reads True - the exact failure on CI run
46203293885 and 46205888759.

This is not inferred from the code alone: the control below parks a seam-holding pass and runs the
real guard test beside it. The seam recorded ONE call it did not own, for the guard test's folder
(`...\agenteyes-243-57ac8c7ae01e4a05aeee88ab7a8bc4b0\ac5`), and the guard test failed with the CI
assertion (`Assert.False() Failure Expected: False Actual: True`).

## The fix

The seam is now a parameter of `Housekeeper.Run` (`beforeDeleteRecordingValidates`, default null),
passed explicitly through `Apply` into `ApplyDeleteRecording`. The static field is gone, so nothing
one caller sets can be seen by another pass. Production callers (Commands.cs, RepairService.cs) pass
nothing, as before. `StorageSettingsTests.RunWithSeam` hands its seam to its own `Run` call. Explicit
passing was chosen over `AsyncLocal` because it is visible at the call site and cannot leak into work
the pass itself schedules.

## Positive control

The SAME harness on both sides: pass A is started on its own thread with a seam that marks Keep on
any directory it is given and, for A's own directory, parks until released. While A is parked inside
its seam, the unmodified `HousekeepingTranscriptGuardTests.Run_AudioNoTranscript_366Days_DeletedWhole`
runs on the test thread. Every step is ordered by an event; the 60 s waits are deadlock guards only.

- Old code: `OldCodeControl.cs.txt` in this folder (compiled only against 1043af7, where the seam can
  only be given through the static).
- New code: `StorageSettingsTests.Run_DeleteRecording_SeamOnOnePass_IsNotInvokedByAConcurrentPass`,
  now part of the suite.

| Run | Result |
|-----|--------|
| Old code, control, 30 runs | **0 passed, 30 failed** - every run: the seam fired for the guard test's `ac5`, guard test failed `Assert.False()` Actual True |
| New code, `StorageSettingsTests` + `HousekeepingTranscriptGuardTests` (136 tests, includes the control test), 30 runs | **30 passed, 0 failed** |

## Acceptance criteria - Expected vs Actual

| # | Criterion | Expected | Actual |
|---|-----------|----------|--------|
| 1 | A seam set on one pass cannot affect a `Housekeeper.Run` on another thread; a test proves it | New test passes: no foreign seam call, guard test's recording deleted, pass A refused its own Keep | PASS - `Run_DeleteRecording_SeamOnOnePass_IsNotInvokedByAConcurrentPass` green 30/30; the same harness fails 30/30 on the old code |
| 2 | The existing re-validation tests in `StorageSettingsTests` still pass | Keep / mux / capture / work-claim refusals all green | PASS - all four green in every one of the 30 loop runs |
| 3 | `dotnet build AgentEyes.sln -c Release` | Build succeeded, 0 errors | PASS - Build succeeded, 0 Error(s) |
| 4 | `dotnet test AgentEyes.sln -c Release` | green | PASS - AgentEyes.Tests 2728 passed, 16 skipped, 0 failed (2744); AgentEyes.Tests.DesktopApp 23 passed |

Not run locally: the Linux and macOS suites (they cannot restore on Windows - NU1201, the Linux
project references a net8.0 desktop project); they compile the guard test, which calls `Run` with the
unchanged five arguments, and CI runs them. `AGENTEYES_FFMPEG_TESTS=1` was not run: nothing in this
change touches the ffmpeg arm (the housekeeping tests write plain bytes and start no ffmpeg).

## Other process-wide static seams in src/ that tests set

Swept with a grep for `internal|public static` delegate / handler / settable members in `src/`, then
for every test file that assigns each one, then that file's xUnit collection. A seam is only exposed
to this race if a test sets it while another class that reaches the same code runs in parallel.

| Seam | Set by | Exposure | Verdict |
|------|--------|----------|---------|
| `Housekeeper.BeforeDeleteRecordingValidates` | StorageSettingsTests (no collection) | read by every `Housekeeper.Run`, including HousekeepingTranscriptGuardTests in parallel | **the #250 race - fixed here** |
| `ManifestStore.InterruptBeforeReplace` | 6 classes | all in `ManifestSeamCollection` (`DisableParallelization = true`) - runs alone | not exposed |
| `PostRecording.MuxStep/ComposeStep/ThumbnailStep/PackageStep/AfterPackaging`, `PostRecordingQueue.Runner/Dispatcher`, `RecordingWorkset.BeforeStepBegins`, `RepairService.ResumeStep/TitleStep/ThumbStep/HousekeepStep` | PostRecording*/MuxCoordinator/Repair*/HostedAiRefusal/HousekeepingRunNow tests | `PostRecordingCollection.Name` is the SAME name as `ManifestSeamCollection` (non-parallel) - runs alone | not exposed |
| `CaptureLock.IdentifyProcess/HostName/ThisHostId` | CaptureOwnershipTests, ProcessIdentityTests | `CaptureOwnershipCollection` (`DisableParallelization = true`) | not exposed |
| `ReleaseSource.DefaultTransport` (tools/AgentEyes.Setup.Engine) | UpdateChannelTests, SetupCliHelpTests | both in `ReleaseTransportSeamCollection`; no other class reaches the default transport | not exposed |
| `PluginRegistry.DefaultTransport` | PluginRegistryChannelTests only | no other test class constructs PluginRegistry's default client | not exposed |
| `UpdateChecker.StartSetup/FetchLatest/Layout/Dispatch/SessionActive/UpdateWaiting/InfoNotice` | UpdateHandoverTests only | no other test class runs UpdateChecker (SessionReadinessTests only reads source text) | not exposed |

The serialized ones are serialized by collections that existed before this issue; no test was moved
into a collection by this change.
