# Issue #260 - QA report (round 1): FAIL

QA session, independent of the developer session. SOREN_NORTH, 2026-11-30.
Branch `issue-260-ffmpeg9-input-options` at 95443a5.

**Result: FAIL - criterion 3 (the opt-in real-ffmpeg tests fail on the Windows CI runner).**
Criteria 1, 2, 4 and 5 were verified and pass; details below so the next round only re-checks AC3.

## Defect (blocks the pass)

**Criterion 3:** "the opt-in real-ffmpeg tests (`AGENTEYES_FFMPEG_TESTS=1`) run a short gdigrab +
dshow capture against the bundled binary." CI always runs the opt-in tests, and on the GitHub
Windows runner three of the new ones fail on every run. `main` (fb24dd3) is green, so this PR is what
turns Windows CI red.

Evidence: CI run 46467559033 (and 46467527300), job `windows`, step "Test AgentEyes.sln with the
ffmpeg-backed tests (AGENTEYES_FFMPEG_TESTS=1)": `Failed: 3, Passed: 2818, Skipped: 3`.

| Test | Expected substring | What ffmpeg 9.1 printed on the runner |
|---|---|---|
| `RealFfmpeg_ScreenPlusMicInputs_AcceptsEveryInputOption` (FfmpegNineInputOptionTests.cs:333) | `Could not find audio only device with name [AgentEyes 260 no such device]` | `Error opening input file audio=AgentEyes 260 no such device.` / `Error opening input: I/O error` (dshow enumerates no audio devices) |
| `RealFfmpeg_CameraInputs_AcceptEveryInputOption` (:351) | `Could not find video device` | `Could not enumerate video devices (or none found).` then `Error opening input: I/O error` |
| `RealFfmpeg_AlwaysOnScreenPlusMicInputs_AcceptEveryInputOption` (:380) | `Could not find audio only device with name [...]` | same as the first row |

Cause: the tests assume dshow has at least one device of the kind asked for, so a wrong name produces
"Could not find ... device". The CI runner has NO DirectShow audio or video devices, so dshow stops
earlier with "Could not enumerate ... (or none found)". The handoff says the tests were written for
"no microphone needed, which is the case on CI", but that was never run on CI before handoff. On
SOREN_NORTH (which has devices) the same tests pass.

What the fix has to keep: the point of these tests is that 9.1 got PAST option parsing. Both stderr
shapes prove that, because both come from the dshow demuxer's device lookup, which runs after the
input options are applied. The assertion has to accept the runner's shape as proof without becoming
an absence check (for example, "no 'cannot be applied' line" alone would pass on a run that never
started ffmpeg). Assert a specific device-lookup line that is present in both environments, and keep
`AssertNoOptionRejected`.

Repro: push the branch, or run the opt-in tests on any Windows box with no DirectShow capture devices.

## Criteria verified (for the next round)

| # | Expected | Actual (QA) | Verdict |
|---|---|---|---|
| 1 | Meetings video starts, records, stops on bundled 9.1; final mp4 plays with audio | Branch build, `QA_RECORD_FFMPEG_DIR` = installed app dir (`ffmpeg version 9.1-essentials_build-www.gyan.dev`). `POST /record/start {preset:Meetings, mic:FDUCE SL40}` -> `State=recording Source=mixed`; `/status` CaptureBytes on raw.mp4 0 -> 145231 -> 180006 -> 214898; `/record/stop` -> 8.74 s. `recording.mp4`: h264 1366x768 + aac, 10.9 s; volumedetect mean -22.2 dB / max -0.5 dB (real sound); transcript produced. `raw.mp4.ffmpeg.log` has no `thread_queue_size`, `cannot be applied` or error line. Reproduced 3 times. | PASS |
| 2a | Camera recording on 9.1 | `preset "Demo Screen Capture With Camera"`, camera = OBS Virtual Camera -> recording, `camera.mp4` h264 1920x1080, 11.7 s. The C920 was held by another app; the app said exactly that ("already in use by another application"), which is past option parsing. | PASS |
| 2b | Always-on capture on 9.1 | `POST /always-on/start` -> `listening`, encoder h264_qsv; after 25 s 1 piece, 0 restarts, no error; stop saved `AlwaysOn\2026-11-30_12-02-23.mp4`: h264 + aac, 24.1 s. | PASS |
| 3 | No AgentEyes command line passes an option 9 rejects; unit test + opt-in real-ffmpeg tests | No `-thread_queue_size` left in any builder under `src/` (Windows, Linux, macOS). The builder sweep test passes (6 shapes). Locally, all 5 opt-in real-ffmpeg tests pass against 9.1. **On CI, 3 of them fail (above).** | **FAIL** |
| 4 | ffmpeg pinned in release.yml and ci.yml by versioned URL + SHA-256 | Both workflows: `GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip` + SHA-256 `b9bbbb3a...58fd`, with a throw on mismatch. The CI log shows the step passed and tests ran from `ffmpeg-9.1-essentials_build\bin\ffmpeg.exe`. `Workflows_DownloadOnePinnedFfmpegAndCheckItsHash` passes. | PASS |
| 5 | Immediate-exit error quotes ffmpeg's first real error line | `FfmpegRecorder.DiagnoseImmediateExit` now leads with `FfmpegErrorLine.Quote`, and the mic is named only on an audio-device failure (FfmpegRecorder.cs:471-505). The test using the verbatim 9.1 stderr from the issue passes. The call sites in ContinuousRecorder and FfmpegCameraRecorder quote ffmpeg too. Not forced live: no way to make 9.1 reject an option without editing code. | PASS (by review + unit test) |

## Gate run by QA

* `dotnet build AgentEyes.sln -c Release`: Build succeeded, 0 Error(s).
* `dotnet test AgentEyes.sln -c Release` with `AGENTEYES_FFMPEG_TESTS=1` and `QA_RECORD_FFMPEG_DIR` set
  to the bundled 9.1: AgentEyes.Tests 2821 passed / 0 failed / 3 skipped; DesktopApp 58 passed.
  `FfmpegNineInputOptionTests` was run separately to confirm that the real-ffmpeg tests ran (not
  skipped) against 9.1.

## Notes for the developer and the gate (not defects)

* The Meetings preset has no mic saved, and `/record/start {preset:"Meetings"}` answers
  `mic is required for this source`. This predates #260 and has nothing to do with it; QA passed the
  mic explicitly.
* The macOS #114 stall on 9.1 and Linux on an older ffmpeg are still not measured (see the handoff).
