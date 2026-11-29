# Review: PR #259

Verdict: FAIL

Reviewed head: `03b0d4c1e447398d5a26c957ca3c7eca3f5b1dde`

## Blocking finding

### 1. The #248 regression test no longer enforces its five-second watchdog bound

`tests/AgentEyes.Tests/MicChainStallTests.cs:408-413` parses the watchdog's own report, but it
only asserts `frozenFor >= 5` and `after < 28`. A report saying the output stayed frozen for 27
seconds with a five-second limit satisfies both assertions. I ran that exact report through the
new regex and conditions; all conditions evaluated true.

This leaves the integration surface unguarded for almost the whole 28-second fixture. The pure
`FfmpegProgressWatchdog` tests prove what `IsStalled` returns when it is called with injected
times. They do not prove that `Ffmpeg.WaitWatched` checks it promptly or that the new progress-pipe
thread delivers the observation promptly. A regression that delays the check or delivery from
about 5 seconds to 27 seconds now stays green. On the recorder's post-processing path, that means
a recording can remain stuck in finalization far beyond its configured liveness limit while this
regression test passes.

The old runner-clock assertion was vulnerable to pool queue delay, but replacing it with the
watchdog's own account still requires an upper bound near the configured five-second limit. The
new assertion is weaker and hides a material watchdog delay, so it does not meet the owner's ruling
for flaky tests.

## Judgment

- The pool-starvation mechanism is real. The recorded stacks show xunit test bodies, blocking
  `Task.Run` work, ffmpeg waits, and synchronous Windows pipe reads occupying pool workers. The
  capped-pool control reproduces the same named test failing because its work never starts.
- The exact 39.5-second CI failure did not record pool state, so attributing every second of that
  original run to this mechanism remains an inference. The evidence does prove the mechanism and a
  controlled reproduction of the same failure shape.
- For the changed `Ffmpeg.RunCore`, `Ffmpeg.WaitWatched`, and `MicMeasure.RunAstats` paths, the
  dedicated readers drain concurrently, preserve line order, join after normal exit and watchdog
  kill, and rethrow reader failures before success can be reported. I found no blocking product-code
  defect in those changed paths.
- The pattern is not removed repository-wide. Unchanged production paths including
  `FfmpegRecorder`, `ContinuousRecorder`, and the camera process wrappers still use
  `BeginErrorReadLine` or `BeginOutputReadLine`. The proof discloses the live recorder path as out of
  scope, and I did not treat those unchanged paths as a new defect in this PR.

## Scope

Read:

- Issues #248 and #189, including their comment histories (neither issue had comments).
- The PR body, commit, checks, and complete 17-file diff at the reviewed head.
- `docs/cencon/proof/flaky-248-189/README.md` and evidence files 01 through 05.
- The repository instructions, `docs/cencon/DEVELOPMENT_METHOD.md`, the changed production and test files, and
  surrounding watchdog, live-recorder, child-registry, and process-pipe call sites.

Ran in this worktree without binding or connecting to port 7882:

- `dotnet build AgentEyes.sln -c Release`: build succeeded, 0 warnings, 0 errors.
- With `AGENTEYES_FFMPEG_TESTS=1`, the exact x64 test DLL and a filter for
  `MicChainStallTests`, `MicChainSampleRateTests`, and `TestHostThreadTests`: 10 of 10 runs passed.
  Every run executed 38 tests with 0 failed and 0 skipped.
- A test inventory of the same filter: 38 named tests, confirming the loop did not pass on an empty
  or partial selection.
- An independent evaluation of the new #248 regex and conditions using a 27-second frozen/elapsed
  watchdog report with a five-second limit: `CurrentTestWouldPass = True`.

Not reached:

- I did not reproduce the original 39.5-second CI event or rerun the uncommitted pool probe against
  old main. Its original run did not capture the pool state needed to recover the exact split.
- I did not run a live recording, an audible smoke, the full Windows suite, or local Linux/macOS
  gates. The requested affected-class loop and Release build ran locally; the head's GitHub checks
  were green when reviewed.

The PR must not merge with the blocking finding above.
