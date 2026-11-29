# Proof: #248 and #189 - the Windows test host starved its own thread pool

Fixes #248 (the watchdog test measured 39.5 s against its bound) and #189 (the opt-in host starves
its own pool). **#248 is #189**: measured below.

## The cause, with evidence

Three things parked BLOCKING work on thread-pool threads. Together they used up every thread the
pool had, and the pool added more far too slowly:

1. **xunit 2.9 ran every test body on a pool thread.** Its default `parallelAlgorithm`
   ("conservative") runs up to ProcessorCount test bodies on `.NET TP Worker` threads. On a 4-core
   runner, ProcessorCount (4) is also the pool's minimum, so 4 blocking tests take all of it.
   Measured: a test body reports `IsThreadPoolThread=True, name=.NET TP Worker`; with `aggressive`,
   `False, name=.NET Long Running Task`.
2. **Every ffmpeg run read its pipes through the pool.** `Ffmpeg.RunCore` and `MicMeasure.RunAstats`
   used `Process.BeginErrorReadLine` / `BeginOutputReadLine`. On Windows each one is a blocking
   `ReadFile` parked on a pool worker for the child's whole life
   (`AsyncOverSyncWithIoCancellation` -> `RandomAccess.ReadAtOffset`). Then `Process.WaitForExit()`
   blocks a pool thread waiting on those readers' end-of-stream task, and that task needs another
   pool thread to complete: a sync-over-async wait.
3. **Tests bounded blocking ffmpeg runs with `Task.Run` + `WaitOne`.** That is one more pool thread
   per test, and the Stopwatch started before the `Task.Run` also counted the time the task waited
   in the pool's queue.

Stacks of the pool workers while a probe item was waiting are in
[evidence/03-what-holds-the-pool.txt](evidence/03-what-holds-the-pool.txt). Every busy worker is a
test body, an `Ffmpeg.RunCore` in `WaitForExit`, a pipe `ReadFile`, or vstest's own socket loop.
CI's windows-latest shows the same set.

**Why #248 is #189:** the test started its Stopwatch, then queued `AudioMix.RunStage` with `Task.Run`.
Under the positive control below, that `Task.Run` never got a thread in 90 s
("RunStage was still running after 90 s"). On CI the pool was slow rather than stuck (worst
measured wait 3.4 s on main), and 39.5 s on the runner's clock is the same mechanism at a worse
moment. The CI failure log carries only the runner's clock, so the exact split of the 39.5 s was
not recoverable from that run.

## The fix

| Change | Where |
|---|---|
| Child pipes drained on dedicated threads (`ChildPipeReader`), no `Begin*ReadLine`, so `WaitForExit` never waits on the pool | `src/AgentEyes.Core/ChildPipeReader.cs`, `Video/Ffmpeg.cs`, `Audio/MicMeasure.cs` |
| Test bodies on xunit's own threads: `parallelAlgorithm: aggressive` | `tests/AgentEyes.Tests/xunit.runner.json` |
| Bounded blocking runs use `OwnThread.Run`, never `Task.Run` (3 tests) | `MicChainStallTests`, `MicChainSampleRateTests`, `OwnThread.cs` |
| #248's test asserts on the watchdog's own account (frozen >= its 5 s limit, fired before output would have resumed at 28 s), not on the runner's clock; the call runs on the test's own thread | `MicChainStallTests.RunStage_OutputStopsAdvancing_IsFailedByTheWatchdog` |
| Regression pins, deterministic: test body off the pool; reader delivers off the pool and rethrows; no `Begin*ReadLine` in the ffmpeg run paths (IL scan, fail-closed) | `tests/AgentEyes.Tests/TestHostThreadTests.cs` |
| The test-host rule, written down; pointer in CLAUDE.md | `docs/testing/test-host-threads.md` |

No `MinThreads` raise, no skip, no retry, no longer timeout, no serialised collection. The bounds
on the two other watchdog tests (60 s / 90 s bounded joins) are unchanged.

## Acceptance criteria - Expected vs Actual

| # | Expected | Actual |
|---|---|---|
| #189 AC1 | Starvation shown during a Windows opt-in run, with numbers | CI windows-latest, main: worst pool wait **3.4 s** opt-in / **2.1 s** default, with 45 and 17 samples over 500 ms; pending up to 123 items; threads 13-18 (run 46222159438, 2 attempts). Locally at 4 CPUs: 2.06 s. [02](evidence/02-pool-probe-summaries.txt) |
| #189 AC2 | Cause named with evidence | The three holders above, from in-process stacks taken during starvation, locally and on CI. [03](evidence/03-what-holds-the-pool.txt) |
| #189 AC3 | After the fix, a pool-hosted item gets a thread within a stated bound under the same run | **Bound: 100 ms.** CI fix branch: worst **30 ms** opt-in, **35 ms** default, never over 500 ms, at most 1-2 items pending, opt-in pool at 5-6 threads (run 46222174313, 2 attempts). Under the hostile control (pool capped at 6): worst **9 ms**. |
| #189 AC4 | #161's dedicated-thread stand-ins removed, or a statement why they stay | They are **not on main**: they exist only on the unmerged #161 branch (PR #175, commit 5eaf3fd), so there is nothing here to remove. Statement: their accept loop calls the synchronous `AcceptTcpClient`, which is blocking work, so rule 1 of the test-host doc keeps it on its own thread, as the documented pattern. A pool-hosted (async) stand-in is now also fine: a fresh pool item waits at most 30 ms on CI (AC3). `OwnedFfmpegTests.OnOwnThread` on main follows the same pattern for a blocking ffmpeg run and stays. |
| #189 AC5 | Test-host rule documented where a seat reads it | `docs/testing/test-host-threads.md`, linked from CLAUDE.md "5. Testing required" |
| #189 AC6 | CI green across several consecutive Windows runs, both arms | Listed in the PR (3+ runs of the final commit). |
| #248 | The watchdog test no longer fails on the runner's clock | Asserts on the watchdog's own numbers; 30/30 local loop; green under the capped control 5/5 where main hung. |

## Positive control

[evidence/04-positive-control.txt](evidence/04-positive-control.txt). In the opt-in arm with
`DOTNET_PROCESSOR_COUNT=4 DOTNET_ThreadPool_ForceMaxWorkerThreads=6`, which stands in for a pool
that is not getting new threads:

- **main:** the #248 test fails ("RunStage was still running after 90 s"). The host then deadlocks
  until blame kills it at 10 minutes, with 1503 of 2747 tests run.
- **fix:** the same control is green 5 of 5 (2751 tests each), with a worst pool wait of 9 ms.

Attribution, from the same control: each fix alone still leaves about 2 s of starvation (pipe
readers only: 2.06 s; test bodies off the pool only: 2.03 s). The 9 ms needs both.

## Gates

[evidence/05-gates.txt](evidence/05-gates.txt): `dotnet build AgentEyes.sln -c Release` clean,
`dotnet test` default and `AGENTEYES_FFMPEG_TESTS=1` green with counts, the 30-iteration loop
(`MicChainStallTests` + `TestHostThreadTests`, opt-in: 30/30), and the mutation check: with
`Ffmpeg.cs` reverted and `xunit.runner.json` removed, both pins fail by name.

## Not proven

- **The macOS and Linux test projects are unchanged.** Their pipes are real async I/O, and #189 was
  Windows-only. The product change (`ChildPipeReader`) runs on every platform, and their CI gates
  cover it.
- **`FfmpegRecorder` (live recording) still uses `BeginErrorReadLine`.** It is one long-lived child
  per recording and is not on any path the opt-in arm runs. It is product behaviour outside this
  issue.
- **The probe is not committed as code.** It is [evidence/01-pool-probe.cs.txt](evidence/01-pool-probe.cs.txt).
  To repeat a measurement, drop it into `tests/AgentEyes.Tests/` as `PoolProbe.cs` and set
  `AGENTEYES_POOL_PROBE=<dir>`.
