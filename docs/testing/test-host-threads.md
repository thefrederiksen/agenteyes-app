# Test-host threads: what may run on the thread pool

Issues #189 and #248. Read this before a test starts a thread, hosts a listener, or bounds a
blocking call.

## The rule

1. **Blocking work never runs on the thread pool.** Blocking work is anything that waits: an
   ffmpeg or other child-process run, `Process.WaitForExit`, `Thread.Sleep`, a synchronous socket
   `Accept`, `Task.Wait` / `.Result`. If a test has to bound such a call (so that a guard that does
   not fire fails the test by name instead of hanging the suite), it runs the call with
   `OwnThread.Run(work, bound, name)` (tests/AgentEyes.Tests/OwnThread.cs). It does not use
   `Task.Run`.
2. **A call that cannot hang runs on the test's own thread.** No wrapper at all. The test body is
   already on xunit's own thread (rule 4).
3. **Short, non-blocking pool work is fine.** Timers, continuations, `async` listeners
   (`AcceptTcpClientAsync`) and stand-ins that `await` are what the pool is for. The host no
   longer starves it: in the opt-in run with the pool CAPPED at 6 threads on 4 CPUs, the longest a
   fresh pool work item waited for a thread was 9 ms (docs/cencon/proof/flaky-248-189/).
4. **Test bodies run on xunit's own threads.** `tests/AgentEyes.Tests/xunit.runner.json` sets
   `"parallelAlgorithm": "aggressive"`. xunit 2.9's default ("conservative") runs every test body
   on a pool thread, so each blocking test held one of the pool's minimum threads.
   `TestHostThreadTests.TestBody_RunsOnXunitsOwnThread_NotOnTheThreadPool` fails if that setting
   is lost.
5. **Child-process pipes are drained on dedicated threads** (`ChildPipeReader`), never with
   `Process.BeginErrorReadLine` / `BeginOutputReadLine`. On Windows those do a blocking `ReadFile`
   on a pool thread for the child's whole life, and `WaitForExit()` then waits on the pool for
   them. This applies to the product's ffmpeg runner too: `FfmpegRunPaths_ReadNoPipeThroughThePool`
   pins it.
6. **A timing bound is asserted on what the code under test observed, not on the runner's
   clock.** A `Stopwatch` started before a `Task.Run` also counts the time the task waited in the
   pool's queue. #248's test measured 39.5 s against a 5 s limit that way.
   The bound still needs a CEILING as well as a floor, derived from the code's own intervals
   (for the stall watchdog: limit + one poll + one progress period), and a control that makes the
   code deliberately late must fail it.

## Why: what was measured

Measured on Windows with `DOTNET_PROCESSOR_COUNT=4` (the CI runner's size), using a sampler
thread that queued a work item every 100 ms and recorded how long it waited for a thread:

| Run (opt-in arm, `AGENTEYES_FFMPEG_TESTS=1`) | Worst pool wait | Result |
|---|---|---|
| main, pool uncapped | 2.06 s | pass |
| main, pool capped at 6 threads | never served (host hung 10 min) | watchdog test fails, run aborted |
| pipe readers fixed only, capped at 6 | 2.06 s | pass |
| test bodies off the pool only, capped at 6 | 2.03 s | pass |
| both fixes, capped at 6 | 9 ms | pass |

The cap stands in for a pool that is not adding threads fast enough, which is what a busy shared
runner looks like. On main, every pool thread was either a blocked test body or a
`Process.WaitForExit()` waiting for a pipe reader that needed another pool thread to finish. That
is a sync-over-async deadlock, and only adding threads breaks it.
