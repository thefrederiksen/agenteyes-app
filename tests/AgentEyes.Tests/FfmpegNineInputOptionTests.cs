using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AgentEyes.AlwaysOn;
using AgentEyes.Video;
using Xunit;
using Xunit.Abstractions;
using Drawing = System.Drawing;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Issue #260: the bundled ffmpeg 9.1 made -thread_queue_size a muxer-only option and refuses
    /// to open any input it precedes, so every Windows video recording failed at start - and the
    /// user was told their microphone was the problem.
    ///
    /// The pure tests (default gate) pin the argument lists and the message. The opt-in tests
    /// (AGENTEYES_FFMPEG_TESTS=1) hand the builders' real argument lists to the real ffmpeg - in CI
    /// and the release build, the pinned 9.1 - and the device tests (AGENTEYES_DEVICE_TESTS=1 as
    /// well) record from this machine's own microphone and camera.
    /// </summary>
    public sealed class FfmpegNineInputOptionTests : IDisposable
    {
        private readonly ITestOutputHelper _out;
        private readonly string _root;

        public FfmpegNineInputOptionTests(ITestOutputHelper output)
        {
            _out = output;
            _root = Path.Combine(Path.GetTempPath(), "agenteyes-260-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }

        // The stderr ffmpeg 9.1 (gyan.dev essentials, the bundled build) printed for the gdigrab
        // command line of 1.13.0, captured verbatim on 2026-11-30.
        private const string NineOneRejectsInputQueue =
            "Option thread_queue_size (set the maximum number of queued packets per stream on the muxer) "
            + "cannot be applied to input url desktop -- you are trying to apply an input option to an output "
            + "file or vice versa. Move this option before the file it belongs to.\n"
            + "Error parsing options for input file desktop.\n"
            + "Error opening input files: Invalid argument\n";

        // ffmpeg 9.1, a DirectShow microphone name that matches no device (captured 2026-11-30).
        private const string NineOneNoSuchMic =
            "[in#0 @ 000002457b9b1600] Could not find audio only device with name [No Such Mic] among source devices of type audio.\n"
            + "[in#0 @ 000002457b9b1600] Searching for audio device within video devices for No Such Mic\n"
            + "[in#0 @ 000002457b9b1600] Could not find audio only device with name [No Such Mic] among source devices of type video.\n"
            + "[in#0 @ 000002457b947340] Error opening input: I/O error\n"
            + "Error opening input file audio=No Such Mic.\n"
            + "Error opening input files: I/O error\n";

        private static readonly Drawing.Rectangle Screen = new(0, 0, 1920, 1080);

        /// <summary>Every argument list AgentEyes builds for a Windows capture input, by name.</summary>
        public static IEnumerable<object[]> WindowsCaptureCommandLines()
        {
            yield return new object[] { "screen, no mic", FfmpegArgs.VideoCapture(Screen, null, 30, 23, "o.mp4") };
            yield return new object[] { "screen + mic + preview",
                FfmpegArgs.VideoCapture(Screen, "Microphone (Yeti)", 30, 23, "o.mp4", Screen, previewStream: true) };
            yield return new object[] { "camera, default mode", FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "c.mp4") };
            yield return new object[] { "camera, chosen mode + mic + preview",
                FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "c.mp4", previewStream: true,
                    mode: new CameraMode("mjpeg", null, 1920, 1080, 30), dshowMic: "Microphone (Yeti)", keyframeInterval: 15) };
            yield return new object[] { "camera preview", FfmpegArgs.CameraPreview("HD Webcam", 320, 180, 10) };
            yield return new object[] { "always-on, mic + system sound",
                AlwaysOnArgs.Capture(Screen, Screen, 10, "libx264", "Microphone (Yeti)", 1.0,
                    @"\\.\pipe\x", new PipeAudioFormat(48000, 2), 0.7, 60, @"C:\work\pieces") };
        }

        [Theory]
        [MemberData(nameof(WindowsCaptureCommandLines))]
        public void CaptureCommandLine_AnyWindowsBuilder_PassesNoThreadQueueSize(string what, List<string> args)
        {
            // ffmpeg 9.1 refuses -thread_queue_size before an input, and AgentEyes never wants the
            // muxer form of it, so it must not appear anywhere in a capture command line.
            Assert.False(args.Contains("-thread_queue_size"),
                $"{what}: -thread_queue_size is in the command line: {string.Join(" ", args)}");
        }

        [Fact]
        public void First_NineOneRejectedInputOption_QuotesTheOptionLineNotTheConsequence()
        {
            string? line = FfmpegErrorLine.First(NineOneRejectsInputQueue);

            Assert.NotNull(line);
            Assert.StartsWith("Option thread_queue_size", line);
            Assert.Contains("cannot be applied to input url desktop", line);
        }

        [Fact]
        public void First_NoSuchMic_QuotesTheDeviceLineWithoutTheAddress()
        {
            string? line = FfmpegErrorLine.First(NineOneNoSuchMic);

            Assert.Equal("[in#0] Could not find audio only device with name [No Such Mic] among source devices of type audio.", line);
        }

        [Fact]
        public void First_ProgressAndIndentedListingLines_AreNeverChosen()
        {
            const string stderr =
                "Input #0, gdigrab, from 'desktop':\n"
                + "  Stream #0:0: Video: bmp, invalid-looking but indented listing line\n"
                + "frame=    1 fps=0.0 q=0.0 size=0KiB time=00:00:00.00 error-free\n"
                + "size=       0KiB time=00:00:00.00 failed-looking progress\n"
                + "[out#0/mp4 @ 0000021be4d8ac80] Could not write header: Invalid argument\n";

            Assert.Equal("[out#0/mp4] Could not write header: Invalid argument", FfmpegErrorLine.First(stderr));
        }

        [Fact]
        public void First_CarriageReturnLineEndings_AreHandled()
        {
            Assert.Equal("Error opening input files: I/O error",
                FfmpegErrorLine.First("Press [q] to stop\r\nError opening input files: I/O error\r\n"));
        }

        [Fact]
        public void First_NoErrorLine_ReturnsNull()
        {
            Assert.Null(FfmpegErrorLine.First("Input #0, gdigrab, from 'desktop':\n  Duration: N/A\n"));
            Assert.Null(FfmpegErrorLine.First(""));
            Assert.Null(FfmpegErrorLine.First(null));
        }

        [Fact]
        public void First_VeryLongLine_IsCutAndMarked()
        {
            string line = FfmpegErrorLine.First("Error " + new string('x', 1000))!;

            Assert.Equal(FfmpegErrorLine.MaxLength + " ...".Length, line.Length);
            Assert.EndsWith(" ...", line);
        }

        [Fact]
        public void Quote_NoErrorLine_SaysSoAndInventsNothing()
        {
            Assert.Equal("ffmpeg printed no error line.", FfmpegErrorLine.Quote("Input #0, gdigrab\n"));
        }

        [Fact]
        public void DiagnoseImmediateExit_NineOneRejectedInputOption_QuotesFfmpegAndDoesNotBlameTheMic()
        {
            // Regression, issue #260: this exact stderr, with a microphone configured, produced
            // "Likely cause: the microphone ... may not match any DirectShow input device."
            string message = FfmpegRecorder.DiagnoseImmediateExit(NineOneRejectsInputQueue,
                "Microphone (FDUCE SL40 Audio Device)");

            Assert.Contains("ffmpeg said: \"Option thread_queue_size", message);
            Assert.Contains("rejected an option", message);
            Assert.DoesNotContain("FDUCE", message);
            Assert.DoesNotContain("may not match", message);
        }

        [Fact]
        public void DiagnoseImmediateExit_UnrecognizedFailureWithAMic_QuotesFfmpegAndDoesNotGuess()
        {
            const string stderr = "[in#1 @ 0000000000000001] Some failure nobody has seen before\n";

            string message = FfmpegRecorder.DiagnoseImmediateExit(stderr, "Microphone (Yeti)");

            Assert.Equal("ffmpeg said: \"[in#1] Some failure nobody has seen before\"", message);
        }

        [Fact]
        public void DiagnoseImmediateExit_MicThatMatchesNoDevice_QuotesFfmpegAndNamesTheMic()
        {
            string message = FfmpegRecorder.DiagnoseImmediateExit(NineOneNoSuchMic, "No Such Mic");

            Assert.Contains("ffmpeg said: \"[in#0] Could not find audio only device", message);
            Assert.Contains("Likely cause: the microphone \"No Such Mic\" may not match any DirectShow input device.", message);
        }

        [Fact]
        public void DiagnoseOpenFailure_NineOneRejectedCameraOption_QuotesFfmpeg()
        {
            const string stderr =
                "Option thread_queue_size (set the maximum number of queued packets per stream on the muxer) "
                + "cannot be applied to input url video=HD Webcam -- you are trying to apply an input option "
                + "to an output file or vice versa. Move this option before the file it belongs to.\n"
                + "Error opening input files: Invalid argument\n";

            string cause = FfmpegCameraRecorder.DiagnoseOpenFailure(stderr, "HD Webcam");

            Assert.Contains("ffmpeg said: \"Option thread_queue_size", cause);
            Assert.DoesNotContain("already in use", cause);
        }

        // ---- the pinned ffmpeg ---------------------------------------------------------------------

        [Fact]
        public void Workflows_DownloadOnePinnedFfmpegAndCheckItsHash()
        {
            // AC4: the ffmpeg CI tests and the release ships is a versioned download checked against
            // a SHA-256, the same one in both workflows, so a new upstream release cannot reach users
            // without a change in this repository.
            var urlRx = new Regex("\\$url = \"(https://[^\"]+)\"");
            var shaRx = new Regex("\\$sha256 = \"([0-9a-f]{64})\"");
            var pins = new List<(string Url, string Sha)>();
            foreach (string wf in new[] { ".github/workflows/ci.yml", ".github/workflows/release.yml" })
            {
                string text = RepoSource.Read(wf);
                // The unpinned "latest release" download must be gone (its name may stay in a comment).
                Assert.DoesNotContain("gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip", text);
                Match url = urlRx.Match(text), sha = shaRx.Match(text);
                Assert.True(url.Success, $"{wf}: no pinned $url for the ffmpeg download");
                Assert.True(sha.Success, $"{wf}: no $sha256 for the ffmpeg download");
                Assert.Matches(@"/\d+\.\d+(\.\d+)?/ffmpeg-\d+\.\d+(\.\d+)?-essentials_build\.zip$", url.Groups[1].Value);
                Assert.Contains("Get-FileHash $zip -Algorithm SHA256", text);
                Assert.Contains("if ($actual -ne $sha256) { throw", text);
                pins.Add((url.Groups[1].Value, sha.Groups[1].Value));
            }
            Assert.Equal(pins[0], pins[1]);
        }

        // ---- the past-option-parsing check the real-ffmpeg tests rely on ---------------------------

        [Fact]
        public void AssertOpenFailedPastOptions_RunnerWithNoDshowDevices_Passes()
        {
            // Verbatim ffmpeg 9.1 stderr from the GitHub Windows runner (CI run 46467559033), which
            // has no DirectShow devices at all: dshow stops at enumeration, past option parsing.
            string stderr =
                "[in#1 @ 00000156683155c0] Could not enumerate audio only devices (or none found).\n" +
                "[in#1 @ 00000156683155c0] Error opening input: I/O error\n" +
                $"Error opening input file audio={NoSuchDevice}.\n" +
                "Error opening input files: I/O error\n";

            AssertOpenFailedPastOptions(stderr, $"audio={NoSuchDevice}");
        }

        [Fact]
        public void AssertOpenFailedPastOptions_MachineWithDshowDevices_Passes()
        {
            // Verbatim ffmpeg 9.1 stderr from a machine that has DirectShow devices (SOREN_NORTH).
            string stderr =
                $"[in#0 @ 000001b6592375c0] Could not find video device with name [{NoSuchDevice}] among source devices of type video.\n" +
                "[in#0 @ 000001b659237440] Error opening input: I/O error\n" +
                $"Error opening input file video={NoSuchDevice}:audio={NoSuchDevice}.\n" +
                "Error opening input files: I/O error\n";

            AssertOpenFailedPastOptions(stderr, $"video={NoSuchDevice}:audio={NoSuchDevice}");
        }

        [Fact]
        public void AssertOpenFailedPastOptions_OptionRejectedByFfmpegNine_Fails()
        {
            // Verbatim ffmpeg 9.1 stderr for the pre-#260 command line: the input never got past its
            // options, so the check must NOT pass on it.
            string stderr =
                "Option thread_queue_size (set the maximum number of queued packets per stream on the muxer) " +
                $"cannot be applied to input url audio={NoSuchDevice} -- you are trying to apply an input option " +
                "to an output file or vice versa. Move this option before the file it belongs to.\n" +
                $"Error parsing options for input file audio={NoSuchDevice}.\n" +
                "Error opening input files: Invalid argument\n";

            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertOpenFailedPastOptions(stderr, $"audio={NoSuchDevice}"));
        }

        [Fact]
        public void AssertOpenFailedPastOptions_EmptyStderr_Fails()
        {
            // A run that never started ffmpeg prints nothing; that is not proof of anything.
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertOpenFailedPastOptions("", $"audio={NoSuchDevice}"));
        }

        // ---- the real ffmpeg (opt-in) --------------------------------------------------------------

        private const string NoSuchDevice = "AgentEyes 260 no such device";

        /// <summary>Run ffmpeg with <paramref name="args"/> on its own thread, bounded; return its
        /// exit code and stderr. Logs the ffmpeg version so a run says which binary it proved.</summary>
        private (int ExitCode, string Stderr) RunFfmpeg(IReadOnlyList<string> args, TimeSpan bound)
        {
            string exe = FfmpegLocator.Ffmpeg();
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            foreach (string a in args) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {exe}");
            var err = new StringBuilder();
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
            p.OutputDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();
            var (finished, error) = OwnThread.Run(() => p.WaitForExit(), bound, "ffmpeg-260");
            if (!finished)
            {
                p.Kill(entireProcessTree: true);
                throw new TimeoutException($"ffmpeg did not finish within {bound}: {exe} {string.Join(" ", args)}");
            }
            if (error != null) throw error;
            p.WaitForExit();
            _out.WriteLine($"{exe} -> exit {p.ExitCode}");
            string text;
            lock (err) text = err.ToString();
            _out.WriteLine(text);
            return (p.ExitCode, text);
        }

        private string FfmpegVersionLine()
        {
            string exe = FfmpegLocator.Ffmpeg();
            var psi = new ProcessStartInfo(exe, "-hide_banner -version")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            string first = "";
            var (finished, _) = OwnThread.Run(() => first = p.StandardOutput.ReadLine() ?? "", TimeSpan.FromSeconds(30), "ffmpeg-version");
            Assert.True(finished, "ffmpeg -version did not answer in 30 s");
            p.WaitForExit(10_000);
            _out.WriteLine(first);
            return first;
        }

        /// <summary>Insert an output duration right before the output path at <paramref name="outputIndex"/>.</summary>
        private static List<string> WithDuration(List<string> args, int outputIndex, int seconds)
        {
            var copy = new List<string>(args);
            copy.InsertRange(outputIndex, new[] { "-t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            return copy;
        }

        /// <summary>An input option ffmpeg did not accept - what ffmpeg 9.1 printed for #260, and the
        /// two forms an unknown option takes.</summary>
        private static void AssertNoOptionRejected(string stderr)
        {
            Assert.DoesNotContain("cannot be applied to input url", stderr);
            Assert.DoesNotContain("Unrecognized option", stderr);
            Assert.DoesNotContain("Option not found", stderr);
            Assert.DoesNotContain("Error parsing options", stderr);
        }

        /// <summary>
        /// ffmpeg got PAST option parsing for the input <paramref name="inputSpec"/> and failed only
        /// when it tried to open it. ffmpeg prints "Error opening input file X." when the demuxer's
        /// open fails - after that input's options were accepted - and "Error parsing options for
        /// input file X." when an option is rejected, which is what 9.1 printed for #260. Asserting
        /// the line by its exact text holds whether dshow has devices of that kind (it says "Could
        /// not find ... device") or none at all, as on the CI runner ("Could not enumerate ...").
        /// Inputs open in command-line order, so it also proves every input before this one opened.
        /// </summary>
        private static void AssertOpenFailedPastOptions(string stderr, string inputSpec)
        {
            Assert.Contains($"Error opening input file {inputSpec}.", stderr);
            Assert.DoesNotContain("Error parsing options for input file", stderr);
        }

        private Drawing.Rectangle SmallRegion => new(0, 0, 320, 240);

        [FfmpegOptInFact]
        public void RealFfmpeg_ScreenCapture_RecordsTwoSeconds()
        {
            FfmpegVersionLine();
            string outPath = Path.Combine(_root, "screen.mp4");
            var args = FfmpegArgs.VideoCapture(SmallRegion, null, 15, 23, outPath);
            args = WithDuration(args, args.IndexOf(outPath), 2);

            var (code, stderr) = RunFfmpeg(args, TimeSpan.FromSeconds(60));

            AssertNoOptionRejected(stderr);
            Assert.Equal(0, code);
            Assert.True(new FileInfo(outPath).Length > 0, "the screen capture wrote nothing");
        }

        [FfmpegOptInFact]
        public void RealFfmpeg_ScreenPlusMicInputs_AcceptsEveryInputOption()
        {
            // No microphone is needed to prove the OPTIONS: ffmpeg parses an input's options before it
            // looks for the device, so a name that matches nothing fails at the device lookup - after
            // gdigrab opened and after the dshow options were accepted. ffmpeg 9.1 with the old
            // command line failed earlier, at the option, which is what the assertions tell apart.
            var args = FfmpegArgs.VideoCapture(SmallRegion, NoSuchDevice, 15, 23, Path.Combine(_root, "m.mp4"));

            var (code, stderr) = RunFfmpeg(args, TimeSpan.FromSeconds(60));

            AssertNoOptionRejected(stderr);
            Assert.NotEqual(0, code);
            AssertOpenFailedPastOptions(stderr, $"audio={NoSuchDevice}");
        }

        [FfmpegOptInFact]
        public void RealFfmpeg_CameraInputs_AcceptEveryInputOption()
        {
            foreach (var (args, inputSpec) in new[]
            {
                (FfmpegArgs.CameraCapture(NoSuchDevice, 30, 23, Path.Combine(_root, "c1.mp4")),
                    $"video={NoSuchDevice}"),
                (FfmpegArgs.CameraCapture(NoSuchDevice, 30, 23, Path.Combine(_root, "c2.mp4"),
                    mode: new CameraMode("mjpeg", null, 1280, 720, 30), dshowMic: NoSuchDevice, keyframeInterval: 15),
                    $"video={NoSuchDevice}:audio={NoSuchDevice}"),
                (FfmpegArgs.CameraPreview(NoSuchDevice, 320, 180, 10),
                    $"video={NoSuchDevice}"),
            })
            {
                var (code, stderr) = RunFfmpeg(args, TimeSpan.FromSeconds(60));

                AssertNoOptionRejected(stderr);
                Assert.NotEqual(0, code);
                AssertOpenFailedPastOptions(stderr, inputSpec);
            }
        }

        [FfmpegOptInFact]
        public void RealFfmpeg_AlwaysOnScreenCapture_RecordsAPiece()
        {
            string pieces = Path.Combine(_root, "pieces");
            Directory.CreateDirectory(pieces);
            var args = AlwaysOnArgs.Capture(SmallRegion, null, 10, "libx264", null, 1.0, null, null, 0.7, 60, pieces);
            args = WithDuration(args, args.IndexOf("segment") - 1, 3);

            var (code, stderr) = RunFfmpeg(args, TimeSpan.FromSeconds(60));

            AssertNoOptionRejected(stderr);
            Assert.Equal(0, code);
            Assert.Single(Directory.GetFiles(pieces, "piece_*.mp4"));
        }

        [FfmpegOptInFact]
        public void RealFfmpeg_AlwaysOnScreenPlusMicInputs_AcceptEveryInputOption()
        {
            var args = AlwaysOnArgs.Capture(SmallRegion, null, 10, "libx264", NoSuchDevice, 1.0, null, null, 0.7, 60,
                Path.Combine(_root, "p2"));

            var (code, stderr) = RunFfmpeg(args, TimeSpan.FromSeconds(60));

            AssertNoOptionRejected(stderr);
            Assert.NotEqual(0, code);
            AssertOpenFailedPastOptions(stderr, $"audio={NoSuchDevice}");
        }

        // ---- this machine's own devices (opt-in twice) ---------------------------------------------

        [DeviceOptInFact]
        public void RealDevices_ScreenPlusFirstMicrophone_RecordsSoundAndPicture()
        {
            FfmpegVersionLine();
            string mic = FfmpegDevices.ListAudio().FirstOrDefault()
                ?? throw new InvalidOperationException("AGENTEYES_DEVICE_TESTS=1 but this machine lists no DirectShow microphone.");
            string outPath = Path.Combine(_root, "screen-mic.mp4");
            var args = FfmpegArgs.VideoCapture(SmallRegion, mic, 15, 23, outPath);
            args = WithDuration(args, args.IndexOf(outPath), 3);

            var (code, stderr) = RunFfmpeg(args, TimeSpan.FromSeconds(60));

            AssertNoOptionRejected(stderr);
            Assert.Equal(0, code);
            AssertHasStream(outPath, "audio");
            AssertHasStream(outPath, "video");
        }

        [DeviceOptInFact]
        public void RealDevices_EveryCameraAtItsChosenMode_AcceptsTheOptions_AndOneRecords()
        {
            // Every listed camera is tried, because one held by another application (a browser in a
            // call) fails at "Could not run graph" - after ffmpeg accepted the options, which is what
            // this proves for each. At least one camera must actually record.
            var cameras = FfmpegDevices.ListVideo();
            if (cameras.Count == 0)
                throw new InvalidOperationException("AGENTEYES_DEVICE_TESTS=1 but this machine lists no DirectShow camera.");
            var recorded = new List<string>();
            foreach (string camera in cameras)
            {
                var mode = CameraModes.Choose(CameraModes.List(camera), 30);
                string outPath = Path.Combine(_root, $"camera{recorded.Count}-{Guid.NewGuid():N}.mp4");
                var args = FfmpegArgs.CameraCapture(camera, 30, 23, outPath, mode: mode);
                args = WithDuration(args, args.IndexOf(outPath), 2);

                var (code, stderr) = RunFfmpeg(args, TimeSpan.FromSeconds(60));

                AssertNoOptionRejected(stderr);
                if (code != 0) continue;
                AssertHasStream(outPath, "video");
                recorded.Add(camera);
            }
            _out.WriteLine($"recorded from: {string.Join(", ", recorded)}");
            Assert.NotEmpty(recorded);
        }

        private void AssertHasStream(string file, string codecType)
        {
            var psi = new ProcessStartInfo(FfmpegLocator.Ffprobe())
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string a in new[] { "-v", "error", "-show_entries", "stream=codec_type,duration", "-of", "csv=p=0", file })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            string text = "";
            var (finished, _) = OwnThread.Run(() => text = p.StandardOutput.ReadToEnd(), TimeSpan.FromSeconds(30), "ffprobe-260");
            Assert.True(finished, "ffprobe did not answer in 30 s");
            p.WaitForExit(10_000);
            _out.WriteLine($"ffprobe {file}: {text}");
            Assert.Contains(codecType, text);
        }
    }

    /// <summary>
    /// A test that records from this machine's REAL microphone or camera (issue #260). It needs
    /// AGENTEYES_FFMPEG_TESTS=1 like every real-ffmpeg test, and AGENTEYES_DEVICE_TESTS=1 as well,
    /// because CI runners have no microphone or camera and it would fail there rather than prove
    /// anything. Shown as SKIPPED, never as passed, when either is unset.
    /// </summary>
    public sealed class DeviceOptInFactAttribute : FactAttribute
    {
        public const string Variable = "AGENTEYES_DEVICE_TESTS";

        public DeviceOptInFactAttribute()
        {
            Skip = FfmpegOptIn.SkipReason
                ?? (Environment.GetEnvironmentVariable(Variable) == "1"
                    ? null
                    : $"records from this machine's real microphone or camera - opt in with {Variable}=1 as well as {FfmpegOptIn.Variable}=1");
        }
    }
}
