# Review: PR #259

Verdict: PASS

Reviewed implementation head: `b455a517ad4f3277bc4c053051582bba723b0cdc`

This supersedes the FAIL review of `03b0d4c1e447398d5a26c957ca3c7eca3f5b1dde`. The developer
accepted that review's blocking finding and fixed it in `1933a4fb2bebcee4c06b21460d6b47abb60b5fa9`.

## Findings

No blocking findings.

## Judgment

- The previous finding is resolved. `StallReportBreach` calculates its ceiling from the same named
  values the runner uses: the 5 s limit plus `Ffmpeg.WatchdogPollInterval` (500 ms) plus
  `Ffmpeg.WatchdogProgressPeriod` (1 s), for 6.5 s. It rejects an early figure, a late figure, and
  a message it cannot parse. The committed 27.0 s case is therefore a breach, not a pass.
- The assertion is not weakened into a runner-clock timeout. The integration test reads the
  watchdog's own frozen-for figure. A detailed local run observed 5.1 s for the real path and
  rejected the forced-late 20.0 s report. Ten complete affected-class runs then executed all 46
  selected cases with no failure or skip. The 1 s scheduling allowance is the named progress
  period, not a retry or a longer process timeout; the test still fails above 6.5 s.
- `WatchdogPollIntervalOverride` cannot cross into a parallel test's run. It is an `AsyncLocal`,
  set only inside `RunFrozenStage`, consumed synchronously by that call's `WaitWatched`, and cleared
  in a `finally` before any assertion. The two pipe-reader threads do not read it and are joined
  before the call returns. The repository-wide use inventory found only the production declaration
  and read plus this paired test set/clear.
- The pool-starvation mechanism is real. The recorded worker stacks and the capped-pool control
  show test bodies, blocking test work, ffmpeg waits, and synchronous pipe reads consuming the
  pool; the control reproduces the named test failing because its work never starts. The original
  39.5 s CI event did not capture pool state, so the exact split of that elapsed time remains
  unrecoverable. Attribution to the demonstrated mechanism is supported by the same failure shape,
  but is not a direct observation of that old run.
- The changed production paths fail safely. `Ffmpeg.RunCore`, `Ffmpeg.WaitWatched`, and
  `MicMeasure.RunAstats` drain both redirected pipes concurrently. On ordinary normal-exit and
  watchdog-kill paths they join both readers before judging success, so a full pipe cannot deadlock
  the child and the final unterminated line is still delivered. A read/callback failure is rethrown
  rather than reported as success. The joins occur outside the callback locks. Normal runs leave no
  reader thread behind, and background reader threads cannot strand application exit.
- The message change from whole seconds to one decimal is a production-visible diagnostic change,
  and the PR and proof disclose it. It preserves the failure behavior and provides the precision
  needed for the 6.5 s assertion.
- The pipe-reader pattern is not removed repository-wide. Unchanged wrappers including
  `ContinuousRecorder`, `FfmpegRecorder`, `ICameraProcess`, `Plugins`, and platform runners still
  call `BeginErrorReadLine` or `BeginOutputReadLine`. They are outside the changed
  `Ffmpeg`/`MicMeasure` test-host path, and this review found no demonstrated failure in those
  unchanged paths. The PR must not be read as a repository-wide removal of that pattern.

## Scope

Read:

- Issues #248 and #189 and their complete comment histories; neither issue has comments.
- The PR body, commit history, comments, check results, and complete current 19-file diff.
- `docs/cencon/proof/flaky-248-189/README.md`, evidence files 01 through 06, and the previous review.
- The repository development rules, the changed production and test files, and the surrounding
  watchdog, child-registry, live-recorder, and process-pipe call sites.

Ran in this worktree without binding or connecting to port 7882:

- `dotnet build AgentEyes.sln -c Release`: `Build succeeded.`, 26 warnings, 0 errors. The warnings
  name files inherited from current main and not changed by this PR.
- A test inventory from the exact x64 DLL for `MicChainStallTests`, `MicChainSampleRateTests`, and
  `TestHostThreadTests`: 46 named cases.
- With `AGENTEYES_FFMPEG_TESTS=1`, that exact x64 DLL and the same three-class filter: 10 of 10 runs
  passed; every run executed 46 tests with 0 failed and 0 skipped.
- A separate detailed nine-case watchdog run: the 27.0 s report was rejected; the real integration
  report was 5.1 s and within the 6.5 s ceiling; the 20.0 s forced-late control was rejected.
- A current source inventory of all `BeginErrorReadLine`, `BeginOutputReadLine`,
  `ChildPipeReader.Start`, and watchdog-interval override call sites.

Not reached:

- I did not reproduce the original 39.5 s CI event or rerun the uncommitted pool probe against old
  main. That old event did not record the pool state needed to reconstruct its exact timing.
- I did not run a live or audible recording smoke, the full local Windows suite, or local
  Linux/macOS gates. The requested Release build and affected-class loop ran locally; final-head CI
  remains a separate merge gate.
