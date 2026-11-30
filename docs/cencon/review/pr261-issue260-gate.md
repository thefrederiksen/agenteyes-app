APPROVE-WITH-FOLLOWUPS

# PR #261 / issue #260 - Review Gate

Reviewed branch `issue-260-ffmpeg9-input-options` at `5f9581f` against `origin/main`.
Read issue #260, both QA reports, the handoff, and the full diff. Re-checked the
installed bundled ffmpeg 9.1 (`9.1-essentials_build-www.gyan.dev`) locally: `-h full`
lists `-thread_queue_size` only under "Advanced per-file options (output-only)"; the
pre-fix gdigrab command line exits -22 and the first real error line is the option
line; a missing-mic command line's first real error line is "Could not find audio
only device"; a 1 s gdigrab without the option exits 0 and writes a file. Did not
re-run the REST recording. Product code has not moved since QA round 1, which did.

## What holds

1. Meetings screen + mic on bundled 9.1. QA round 1, three REST runs: recording,
   growing raw.mp4, final mp4 with audio (volumedetect mean -22.2 dB). The builders
   no longer pass `-thread_queue_size` (`src/AgentEyes.Core/Video/FfmpegArgs.cs:43-69`).
   `-audio_buffer_size 80` is still there, so the #125 tail guard is intact.
2. Camera and always-on. QA round 1: camera.mp4 from OBS Virtual Camera, and a 24.1 s
   always-on piece (h264 + aac, 0 restarts). Camera mode options (`-vcodec`,
   `-rtbufsize`) are exercised by `RealFfmpeg_CameraInputs_AcceptEveryInputOption`,
   which CI ran against the pinned 9.1.
3. No Windows capture builder passes the rejected option. The six-shape sweep plus
   the opt-in tests assert ffmpeg's own line `Error opening input file <spec>.` and
   reject the pre-fix line `Error parsing options for input file`. Empty stderr fails
   that helper. CI run 46469959603 on `54456e2` is green with
   `AGENTEYES_FFMPEG_TESTS=1` (2825 passed, 0 failed).
4. `ci.yml` and `release.yml` pin the same versioned URL and SHA-256, and the
   workflow throws on a mismatch. `release.yml` passes that directory to
   `build-release.ps1 -FfmpegDir`, so the zip users install is that pin. The
   workflow test requires both files to agree and requires the hash check to be
   present.
5. An immediate exit quotes ffmpeg's first real error line. On the real 9.1 stderr
   for the bug in the issue, `FfmpegErrorLine.First` selects the option line, not
   the banner (the configuration line is indented and is skipped) and not
   "Error opening input files". A configured microphone is named only for an audio
   device failure. `DiagnoseImmediateExit_NineOneRejectedInputOption_QuotesFfmpegAndDoesNotBlameTheMic`
   uses the verbatim stderr from the issue.

The round-1 CI failure (three opt-in tests required "Could not find ... device",
which dshow prints only when it has devices) is fixed. The new assertion matches
what 9.1 printed on the runner that has none.

## Follow-ups (not blocking)

These do not fail an acceptance criterion. Criterion 3 says no AgentEyes command
line passes an option ffmpeg 9 rejects, and the issue told the developer to keep
one command line for the one pinned version rather than branch on ffmpeg version.
The Windows measurement that decision asked for is in
`src/AgentEyes.Core/Video/FfmpegArgs.cs:44-50`. The items below are the cost of
applying that one command line on platforms that do not ship the pinned binary.

### 1. macOS microphone capture lost the #114 queue, and nothing measures the stall

`src/AgentEyes.Core/Platform/Mac/AvfStream.cs:98` opens the avfoundation mic with
no `-thread_queue_size`. The comment at lines 90-97 records why it was there:
ffmpeg's avfoundation demuxer holds one sample buffer, and a 60.05 s capture
taken while the service transcribed its backlog kept 25.15 s without the queue
(ffmpeg 9.0.2). The loss is silent.

Homebrew's ffmpeg formula moved to 9.1 on 2026-11-21. A Mac already on 9.1 cannot
keep the option: ffmpeg refuses to open the input, and the mic capture never
starts. A Mac still on 9.0.2 still accepts the option, and this PR restores the
measured loss on that machine today. The two comments in this PR disagree about
which of those is current (`AvfStream.cs:95` says "next upgrade";
`tests/AgentEyes.Tests.Mac/MacFfmpegArgsTests.cs:293` says Homebrew installs it
now).

`AvfStreamArguments_PassNoInputQueueOption_FfmpegNineOneRejectsIt`
(`MacFfmpegArgsTests.cs:301-305`) used to require the queue. It now asserts the
option is absent, so a stall that drops audio keeps the suite green. There is no
9.1-legal input option that replaces it (`ffmpeg -h full` input-only list is seek
and readrate only).

Failure scenario: on a Mac whose Homebrew ffmpeg is still 9.0.2, record while
transcription runs. The mic WAV keeps on the order of 25 s of a 60 s take, with
no error line. On a Mac already on 9.1 the capture starts, and nobody has measured
whether the same stall is back.

File a follow-up to measure that stall on a Mac with ffmpeg 9.1. If samples are
dropped, the remedy has to be something 9.1 accepts (the muxer form of
`-thread_queue_size` does not drain the device). Do not put the option back in
front of `-i`.

### 2. Linux capture and the always-on system-sound pipe lost the same queue, unmeasured

`src/AgentEyes.Core/Platform/Linux/FfmpegArgs.Linux.cs:31` (x11grab), `:74` (pulse)
and `:89` (v4l2) no longer pass `-thread_queue_size`. Current Ubuntu archives are
not 9.1 (24.04 is 6.1.1, 26.04 is 8.0.1, 26.10 is 8.1.2). Those builds still
accept the option. It was there to absorb x11grab warmup drops. Nothing in this
PR measures frame drops or the end of the mic on those builds.

`src/AgentEyes.Core/AlwaysOn/AlwaysOnArgs.cs:107-111` drops it from the f32le
system-sound pipe as well. QA's always-on run used the default mic path (aac,
0 restarts, 25 s). The pipe path was not in that run. If the encoder stalls, the
pipe reader blocks, the feeder hits its stall limit, and always-on restarts.
That used to be what the queue was for.

Failure scenario: a Linux recording on apt ffmpeg 6.x/7.x/8.x drops more frames
at start than the build this replaced, or an always-on capture with system sound
restarts under encoder load. Measure both. Same constraint as the Mac follow-up:
one command line, no input-side `-thread_queue_size`.

## Notes for the orchestrator

- The pull request is still a draft. Mark it ready before the squash-merge.
- Do not treat the Mac or Linux follow-up as a reason to put `-thread_queue_size`
  back in front of an input. That is the bug this PR fixes.
