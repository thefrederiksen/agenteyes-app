# Issue #251 - PreviewTapTests.Dispose_WhileThePublisherIsWedged: "Access to screen.jpg is denied" in teardown

## Verdict: a test teardown race, not a product race

The product behaves as designed. `PreviewTap.Dispose` joins the publisher for at most 3 s and is
REQUIRED to return while a wedged publisher is still stuck in a filesystem call (issue #33, AC10).
When that publisher is later let go, it finishes the one chore it still owes - removing
`screen.jpg` through `PreviewChores` - on its own thread. Nothing holds an open handle on
`screen.jpg` when Dispose returns: the test's injected writer calls `File.WriteAllBytes`, which closes
the file, BEFORE it blocks.

The test was the problem. Its last line was `stalled.Set()`, which releases the publisher, and then
the method returned. xUnit then ran the class teardown, `Directory.Delete(_dir, recursive: true)`,
at the same moment as the publisher's removal of `screen.jpg` on the chores thread. Two deletes of
one file at once: when the chores thread has the file in delete-pending state, Windows fails the
other delete with ERROR_ACCESS_DENIED, which .NET throws as `UnauthorizedAccessException`. The
teardown only caught `IOException`, so it surfaced as a test failure.

### Evidence for the cause

1. The recorded stack traces (`docs/cencon/proof/issue-94/qa-evidence.txt` lines 44-51 and
   `issue-151/qa-windows/merge-optin-run1-flake.txt`) put the exception in the TEST CLASS's
   `Dispose()`, inside `FileSystem.RemoveDirectoryRecursive` - the teardown, not the product.
2. The code path, in order: `stalled.Set()` -> the publisher returns from the injected write ->
   `_removeFrameFile` is 1 (set by Dispose) -> `RemoveFrameFile()` -> `PreviewChores.Remove` ->
   `DoRemove` -> `File.Delete(screen.jpg)` on the chores thread. The test thread meanwhile returns
   and teardown deletes the same directory.
3. The positive control below measured the publisher still alive when teardown starts in
   **400 of 400** trials with the old ending.

## The fix

* `PreviewTap.WaitForPublisherToEnd(ms)` - a test-only join on the publisher thread, the counterpart
  of the existing `WaitForDrain`. It changes no product behaviour; Dispose still returns within its
  bounded joins.
* `Dispose_WhileThePublisherIsWedged_ReturnsAndDoesNoFileWorkOfItsOwn` now, after `stalled.Set()`,
  asserts the publisher ends (10 s - a failure here is a real defect, not a wait that hides one),
  and then asserts the frame file is GONE: the promise "the publisher removes the frame once the path
  answers" is now checked rather than raced. It also waits for the drain before Dispose so no late
  offer can be published after the release.
* The two other tests that release a stalled publisher
  (`Drain_WhilePublishingIsStalledForever_StillReadsThePipeToTheEnd`,
  `TurningThePreviewOff_WhileThePublisherIsStalled_ReturnsAtOnce`) call Dispose after the release,
  but Dispose's join is bounded, so they also now assert the publisher ended before the test ends.

No `[Skip]`, no retry, no timeout raised, no collection change, no env-var opt-out. The teardown's
catch was left as it was: after the fix nothing is touching the directory when it runs.

## Acceptance criteria - Expected vs Actual

| # | Criterion | Expected | Actual |
|---|-----------|----------|--------|
| 1 | Cause named with evidence | What races, and with what | Teardown `Directory.Delete` races the released publisher's `File.Delete(screen.jpg)` on the chores thread; stack traces + code path above; publisher alive at teardown in 400/400 old-shape trials |
| 2 | Positive control, old shape | Reproduces the CI error | `control-run1.txt`: **4/400** `UnauthorizedAccessException: Access to the path 'screen.jpg' is denied.` `control-run2.txt`: **4/400**, same message |
| 2 | Positive control, new shape | 0 failures | `control-run1.txt` and `control-run2.txt`: **0/400** each |
| 3 | `dotnet build AgentEyes.sln -c Release` | Build succeeded, 0 errors | Build succeeded, 0 Error(s) |
| 3 | `dotnet test AgentEyes.sln -c Release` | Green | `full-gate.txt`: AgentEyes.Tests 2727 passed / 16 skipped (opt-in) / 0 failed; DesktopApp 23 passed |
| 3 | Same with `AGENTEYES_FFMPEG_TESTS=1` | Green | `full-gate-ffmpeg-optin.txt`: 2746 passed / 1 skipped / 0 failed; DesktopApp 23 passed. (The change does not touch the opt-in arm; run anyway.) |
| 3 | `PreviewTapTests` in a loop, 30 runs | 30/30 | `loop-30.txt`: **PASS 30/30** (24 tests each run) |
| 4 | PR to main, CI green, 3 reruns | Every run green | Listed in the PR body |

The control harness is `Issue251ControlTests.cs.txt` in this folder. It was compiled into the test
project for the two control runs and then removed from the suite. Each trial runs the test's own body
in its own directory and then does exactly what the class teardown does. 40 trials run in parallel,
10 rounds.

## Sweep: other teardowns that delete a directory while a background writer may still run

There are 61 test files whose `Dispose()` deletes a directory. I ranked them by background-work
markers (threads, `Task.Run`, timers, `Process.Start`, injected stalls) and read every one that
starts background work:

| File | Background work | Same shape? |
|------|-----------------|-------------|
| `PreviewTapTests` (3 stall tests) | publisher thread released at the end | **Yes - fixed here** |
| `HudResponsivenessTests` | `BackgroundFileWriter` | No - every stalled writer is `Flush`ed and/or `Stop`ped before the test ends, and the stalled write itself touches no disk |
| `PreviewChoresTests` | chores worker wedged, released at the end | No - the injected chore touches no disk |
| `CaptureWatchdogWiringTests` | `Task.Run(h.Check)`, stand-in process | No - the task is waited on; the process is killed in `finally` |
| `MicChainStallTests`, `MicChainSampleRateTests` | `Task.Run` around ffmpeg | No - waited on; the test fails by name if it did not finish |
| `PostRecordingQueueTests` | `Task.Run(Drain)` | No - waited on |
| `ProcessIdentityTests` | child processes | No - killed and waited for in Dispose |
| `UpdateRestartCycleTests`, `UpdateStageSwapTests`, `SetupEngineTests`, `SetupCliRestartTests`, `UpdateChannelTests`, `WizardInstallRunnerTests`, `TranscriptPresenceTests`, `CameraFailurePathTests`, `UpdateHandoverTests`, `AlwaysOnStallTests` | none started by the test (marker hits were words like "Installed" / "stalled" in text) | No |

What the sweep did not cover: a background writer started inside product code that a test does
not know about. The grep finds only work the test starts itself.

## A product observation (not fixed here, not the cause of this flake)

A publisher that is released AFTER Dispose still does its last removal, and that removal is aimed
at a fixed path (`PreviewPaths.Frame(track)`). If a NEW recording's tap is already publishing to
that path by then, the old publisher deletes the new recording's frame once. The HUD then shows "no
frame" until the next publish about 100 ms later. A production publisher wedged inside
`WriteFrameToDisk` could also finish its `File.Move` and put one old frame over a new one. Both only
happen after a filesystem stall long enough to outlast a stop and a restart, and both cost one
frame. They are reported to the lead to decide on, not fixed in this test-only change.
