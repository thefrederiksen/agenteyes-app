# Issue #260 - QA report (round 2): PASS

QA session, independent of the developer session. SOREN_NORTH, 2026-11-30.
Branch `issue-260-ffmpeg9-input-options` at 54456e2. Round 1 report: `qa-report.md` (AC1, AC2, AC4,
AC5 verified there; round 2 changed only `tests/AgentEyes.Tests/FfmpegNineInputOptionTests.cs` and
the handoff, so no product code moved and those verdicts stand).

**Result: VERIFIED - all acceptance criteria met.**

## The round 1 defect (AC3) - fixed

Round 1: three opt-in real-ffmpeg tests expected `Could not find ... device`, which dshow prints only
when it has devices; the GitHub Windows runner has none.

Round 2 (FfmpegNineInputOptionTests.cs:363 `AssertOpenFailedPastOptions`) asserts the PRESENCE of
ffmpeg's own line `Error opening input file <spec>.` and the absence of `Error parsing options for
input file`. Review:

- It is a presence check of a specific line, not an absence-only check; an empty stderr fails it
  (unit test `AssertOpenFailedPastOptions_EmptyStderr_Fails`).
- The three call sites (:399, :420, :449) pass the exact input spec, and `AssertNoOptionRejected`
  plus `Assert.NotEqual(0, code)` are kept.
- For screen + mic, inputs open in command-line order, so the mic's open line also proves gdigrab's
  options were accepted.

Both stderr shapes confirmed LIVE by QA against the installed bundled ffmpeg
(`9.1-essentials_build-www.gyan.dev`), not taken from the handoff:

| Command | 9.1 printed |
|---|---|
| `-f dshow -thread_queue_size 1024 -i "audio=AgentEyes 260 no such device"` (pre-#260 shape) | `Option thread_queue_size ... cannot be applied to input url ...` / `Error parsing options for input file audio=AgentEyes 260 no such device.` - matches the verbatim text in `AssertOpenFailedPastOptions_OptionRejectedByFfmpegNine_Fails` |
| `-f dshow -i "audio=AgentEyes 260 no such device"` (post-#260 shape) | `Could not find audio only device ...` / `Error opening input file audio=AgentEyes 260 no such device.` - the line the check asserts |

## Gate run by QA

| Run | Result |
|---|---|
| `dotnet build AgentEyes.sln -c Release` | Build succeeded, 0 Error(s) |
| `AGENTEYES_FFMPEG_TESTS=1 dotnet test AgentEyes.sln -c Release` | AgentEyes.Tests 2825 passed / 0 failed / 3 skipped; DesktopApp 58 passed |
| FfmpegNineInputOptionTests, opt-in, `QA_RECORD_FFMPEG_DIR` = the installed bundled 9.1 | 27 passed / 0 failed / 2 skipped (the two `RealDevices_*` tests, opt-in twice) |
| CI run 46469959603 on 54456e2, Windows step with `AGENTEYES_FFMPEG_TESTS=1` (pinned 9.1 zip, hash checked) | 2825 passed / 0 failed / 3 skipped; all jobs green |

Note: on this machine the full-suite run resolved ffmpeg 8.0.1 from PATH (the test bin has no bundled
ffmpeg), which is why QA re-ran the #260 class with `QA_RECORD_FFMPEG_DIR` pointed at 9.1. CI uses the
pinned 9.1, and it is the runner with no dshow devices that failed round 1.

## Per criterion

| # | Criterion | Verdict | Evidence |
|---|---|---|---|
| 1 | Meetings video starts/records/stops on 9.1 | PASS | Round 1 live REST run; no product code changed since |
| 2 | Camera + always-on | PASS | Round 1 live runs; no product code changed since |
| 3 | No rejected option; unit test on arg lists; opt-in real-ffmpeg gdigrab + dshow tests | PASS | Above: local 9.1 + CI runner both green |
| 4 | ffmpeg pinned with SHA-256 in release.yml and ci.yml | PASS | Round 1; ci.yml:99-104 unchanged; CI download step passed |
| 5 | Immediate-exit error quotes ffmpeg's first real error line | PASS | Round 1; no product code changed since |

Not proven by QA: the macOS #114 mic-stall case on 9.1 and Linux on an older apt ffmpeg (the
developer's handoff lists these as unmeasured too; neither is an acceptance criterion of #260).
