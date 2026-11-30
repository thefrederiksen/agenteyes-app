# Issue #260 - Developer handoff

**Issue:** [Recorder] Windows: every video recording fails to start - bundled ffmpeg 9.1 rejects
`-thread_queue_size` as an input option.

I believe this is finished. Build clean, `dotnet test AgentEyes.sln -c Release` green with the
real-ffmpeg tests on (see "Gate" below).

## Root cause, reproduced

The bundled ffmpeg is `9.1-essentials_build-www.gyan.dev`. Its `ffmpeg.exe` has the same SHA-256
(`ed8f66cb...62bc07`) as the one in `ffmpeg-9.1-essentials_build.zip`. In 9.1, `ffmpeg -h full`
lists `-thread_queue_size` only under "Advanced per-file options (output-only)", described as "on the
muxer". In 8.0.1 it was listed under "(input and output)", "from the demuxer". With the 1.13.0 gdigrab
command line, 9.1 prints the error in the issue and exits. The same command without the option records.

## Decision: does ffmpeg 9 need the input-side buffer?

No. 9.1 has no input-side equivalent (nothing in `-h full`, nothing in the gdigrab/dshow demuxer
options except dshow's existing `-audio_buffer_size` / `-rtbufsize`). So I measured whether it is
needed. Setup: SOREN_NORTH, 20 s of gdigrab 1920x1080 at 30 fps plus the dshow mic
(`-audio_buffer_size 80`), libx264 veryfast, two runs each:

| ffmpeg | input queue | dropped frames (run 1, run 2) | audio duration |
|---|---|---|---|
| 9.1 (bundled) | none (not available) | 2, 3 | 20.0 s, 20.0 s |
| 8.0.1 | `-thread_queue_size 1024` | 3, 5 | 20.0 s, 20.0 s |
| 8.0.1 | none | 3, 13 | - |

9.1 without the option did as well as 8.0.1 with it. There is one command line, for the one pinned
version. The measurement is recorded in the comment in `FfmpegArgs.VideoCapture`.

## What changed

* **Every builder drops `-thread_queue_size`**: Windows `FfmpegArgs` (gdigrab, dshow mic, camera,
  camera preview) and `AlwaysOnArgs` (gdigrab, dshow mic, system-sound pipe). Linux
  (`FfmpegArgs.Linux.cs`: x11grab, pulse, v4l2) and macOS (`FfmpegArgs.Mac.cs`: screen and camera;
  `AvfStream.cs`: mic) lose it too, because 9.1 rejects it on every platform.
* **Pinned ffmpeg** in `ci.yml` and `release.yml`:
  `https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip`,
  SHA-256 `b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd`. The step fails on a hash
  mismatch. The same zip from gyan.dev's own `packages/` URL has the same hash, and so does
  gyan.dev's published `.sha256`.
* **Error message quotes ffmpeg.** New `Video/FfmpegErrorLine.cs` finds the first stderr line that
  reports a failure. It skips progress lines and the indented stream listing, and strips the
  `@ 0x...` address. Used in:
  * `FfmpegRecorder` (screen recording): `ffmpeg exited immediately (code N). ffmpeg said: "<line>"
    [Likely cause: ...] See <log>.` The microphone is now named ONLY when ffmpeg says it could not
    find/open an audio device. A rejected option (now including 9.1's "cannot be applied to input
    url") says the device is not the problem.
  * `FfmpegCameraRecorder.DiagnoseOpenFailure`: the "unrecognized" case quotes ffmpeg instead of only
    pointing at the log.
  * `ContinuousRecorder` (always-on): leads with the quoted first error line, then the tail as before.

## Acceptance criteria -> how QA verifies

| # | Criterion | Implemented | How to verify |
|---|---|---|---|
| 1 | Meetings video recording starts/records/stops with bundled 9.1 | gdigrab + dshow mic args carry no input queue option | Build this branch, put the bundled 9.1 next to it (or install). `POST /record/start` (Meetings preset) -> `GET /status` = `recording`, `raw.mp4` growing -> `POST /record/stop` -> final mp4 has video + audio (ffprobe), plays with sound. |
| 2 | Camera recording and always-on | camera, camera preview, always-on args cleaned | Camera preset via `/record/start` -> `camera.mp4` has video. Always-on: enable it and check a `piece_*.mp4` appears. Opt-in tests below run the exact builder args. |
| 3 | No AgentEyes command line passes an option 9 rejects; unit test + opt-in real-ffmpeg tests | `FfmpegNineInputOptionTests` | Pure: `CaptureCommandLine_AnyWindowsBuilder_PassesNoThreadQueueSize` (6 builder shapes). Opt-in (`AGENTEYES_FFMPEG_TESTS=1`, `QA_RECORD_FFMPEG_DIR` = the 9.1 dir): `RealFfmpeg_ScreenCapture_RecordsTwoSeconds`, `RealFfmpeg_ScreenPlusMicInputs_AcceptsEveryInputOption`, `RealFfmpeg_CameraInputs_AcceptEveryInputOption`, `RealFfmpeg_AlwaysOnScreenCapture_RecordsAPiece`, `RealFfmpeg_AlwaysOnScreenPlusMicInputs_AcceptEveryInputOption`. The "accepts" tests use a device name that matches nothing. ffmpeg parses an input's options before it looks up the device, so reaching "Could not find ... device" proves the options were accepted, with no microphone needed, which is the case on CI. Real-device tests also need `AGENTEYES_DEVICE_TESTS=1`: `RealDevices_ScreenPlusFirstMicrophone_RecordsSoundAndPicture`, `RealDevices_EveryCameraAtItsChosenMode_AcceptsTheOptions_AndOneRecords`. |
| 4 | ffmpeg pinned in both workflows with SHA-256 | see above | `Workflows_DownloadOnePinnedFfmpegAndCheckItsHash` (both files, same URL+hash, hash checked, no unpinned URL). The first CI run on the PR exercises the download. |
| 5 | Immediate-exit error quotes ffmpeg's first real error line | `FfmpegErrorLine` + three call sites | `DiagnoseImmediateExit_NineOneRejectedInputOption_QuotesFfmpegAndDoesNotBlameTheMic` uses the verbatim 9.1 stderr from the issue. Live: with the OLD 1.13.0 build, the message names the mic. With this build, you can force a failure with a nonexistent mic or a bad region, and the message shows `ffmpeg said: "..."`. |

## Gate (run by me, 2026-11-30, SOREN_NORTH)

* `dotnet build AgentEyes.sln -c Release`: Build succeeded, 0 Error(s), no new warnings.
* `dotnet test AgentEyes.sln -c Release` with `AGENTEYES_FFMPEG_TESTS=1` and
  `QA_RECORD_FFMPEG_DIR=%LOCALAPPDATA%\AgentEyes\app` (the bundled 9.1): AgentEyes.Tests 2821 passed,
  0 failed, 3 skipped (the 2 device tests + 1 pre-existing). DesktopApp 58 passed.
* Device tests (`AGENTEYES_DEVICE_TESTS=1` too), both PASSED on 9.1. Screen + FDUCE SL40 mic: 3.0 s
  with video and audio. Cameras: the C920 was held by another app ("Could not run graph", which is
  past option parsing), and OBS Virtual Camera recorded 2.03 s.
* Mutation: with `-thread_queue_size 1024` put back before gdigrab, 4 tests fail, 2 of them against
  the real 9.1 binary. I restored the file.
* Mac test classes touched (`MacFfmpegArgsTests`, `MacDeviceWordingTests`,
  `MacForeignFfmpegOptionTests`): 41 passed. They ran on Windows; the full Mac and Linux suites run
  on CI (the Linux project does not restore on Windows).

## Not proven / flagged for QA and the gate

* **macOS mic stall (#114).** `AvfStream` had `-thread_queue_size 1024` so the one-buffer avfoundation
  demuxer kept draining while the pipe stalled. On ffmpeg 9.0.2 it was measured as needed. On 9.1 the
  option cannot be passed at all: keeping it means the Mac mic capture never starts once Homebrew
  delivers 9.1. Whether 9.1's own demuxer queue rides out that stall is **not measured on a Mac**. It
  deserves a measurement on devthrottle-mac-mini with 9.1.
* **Linux with an older ffmpeg** (apt's 6.x/7.x) now runs without the input queue. Not measured.
* I did not drive the running app (REST/UIA). The proof above is the builders' exact argument lists
  run against the bundled binary. A `gui-smoke`/`api-smoke` run on a build of this branch is the
  running-app proof for AC1/AC2. **api-smoke is worth running** (recording start/stop path).
* QA reminders: use REST / UIA / PrintWindow, never force-foreground plus synthesized input without
  warning the owner. The recording HUD is capture-excluded, so assert recording state via `/status`
  or UIA.

## CenCon impact

No drift. The component map and the visible/controllable posture are unchanged. The only
user-visible change is the wording of a start-failure error.

## Round 2 - QA round 1 defect fixed (CI runner has no DirectShow devices)

QA round 1 failed AC3: three opt-in real-ffmpeg tests asserted `Could not find ... device`, which
dshow prints only when it has at least one device of that kind. The GitHub Windows runner has none,
so dshow stops earlier with `Could not enumerate ... (or none found)`.

**Fix (tests only, no product code changed).** The three tests now assert, by exact text, the line
ffmpeg itself prints when opening a named input fails AFTER its options were accepted:
`Error opening input file <spec>.` - and that `Error parsing options for input file` is absent.
That second line is what 9.1 prints when it rejects an input option (verified against the bundled
9.1 with `-thread_queue_size 1024` before a dshow input). Both are ffmpeg's own per-input lines
from `open_files` in fftools, so they do not depend on what devices the machine has.
`AssertNoOptionRejected` is kept. The check is a PRESENCE check: an empty stderr fails it.

* Helper: `AssertOpenFailedPastOptions(stderr, inputSpec)` in `FfmpegNineInputOptionTests.cs`.
* Specs asserted: `audio=<name>` (screen+mic, always-on+mic), `video=<name>` (camera default, camera
  preview), `video=<name>:audio=<name>` (camera chosen mode + mic).
* Four new always-on unit tests prove the helper both ways on VERBATIM 9.1 stderr: the runner's
  no-devices shape (CI run 46467559033) passes; this machine's has-devices shape passes; the 9.1
  option-rejected shape fails; empty stderr fails.

**Gate (this round, SOREN_NORTH, bundled 9.1 via `QA_RECORD_FFMPEG_DIR`, `AGENTEYES_FFMPEG_TESTS=1`):**
build clean (0 errors); AgentEyes.Tests 2825 passed / 0 failed / 3 skipped; DesktopApp 58 passed.

**How QA verifies:** the PR's Windows CI job (it always runs the opt-in tests) must be green on the
runner that has no devices; the four `AssertOpenFailedPastOptions_*` tests show the assertion
discriminates. AC1, AC2, AC4, AC5 were verified in QA round 1 and are untouched by this round.

I believe this is finished.
