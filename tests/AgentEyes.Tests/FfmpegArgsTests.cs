using System.Collections.Generic;
using System.Drawing;
using Xunit;
using AgentEyes.Video;

namespace AgentEyes.Tests
{
    public class FfmpegArgsTests
    {
        private static string Join(IReadOnlyList<string> a) => string.Join(" ", a);

        [Fact]
        public void VideoCapture_includes_gdigrab_offsets_and_size()
        {
            var args = FfmpegArgs.VideoCapture(new Rectangle(2560, 0, 1920, 1080), null, 30, 23, "out.mp4");
            string s = Join(args);
            Assert.Contains("-f gdigrab", s);
            Assert.Contains("-offset_x 2560", s);
            Assert.Contains("-offset_y 0", s);
            Assert.Contains("-video_size 1920x1080", s);
            Assert.Contains("-i desktop", s);
            Assert.EndsWith("out.mp4", s);
        }

        [Fact]
        public void VideoCapture_without_mic_has_no_audio_input_or_codec()
        {
            var args = FfmpegArgs.VideoCapture(new Rectangle(0, 0, 1280, 720), null, 30, 23, "o.mp4");
            string s = Join(args);
            Assert.DoesNotContain("dshow", s);
            Assert.DoesNotContain("-c:a", s);
            Assert.Contains("libx264", s);
        }

        [Fact]
        public void VideoCapture_with_mic_adds_dshow_and_aac()
        {
            var args = FfmpegArgs.VideoCapture(new Rectangle(0, 0, 1280, 720), "Microphone (Yeti)", 30, 23, "o.mp4");
            Assert.Contains("dshow", args);
            Assert.Contains("audio=Microphone (Yeti)", args);
            Assert.Contains("aac", args);
        }

        [Fact]
        public void VideoCapture_with_mic_sets_small_dshow_buffer_so_stop_does_not_drop_the_tail()
        {
            // Issue #125: without a small dshow audio buffer the final ~2.4s of mic audio sat
            // un-read in the device buffer and was discarded when the capture stopped.
            var args = FfmpegArgs.VideoCapture(new Rectangle(0, 0, 1280, 720), "Microphone (Yeti)", 30, 23, "o.mp4");
            string s = Join(args);
            Assert.Contains("-audio_buffer_size 80", s);
            // Issue #260: ffmpeg 9.1 refuses -thread_queue_size before an input.
            Assert.DoesNotContain("-thread_queue_size", s);
        }

        [Fact]
        public void VideoCapture_without_mic_has_no_audio_buffer_option()
        {
            // audio_buffer_size is a dshow input option; it must not appear on a video-only capture.
            var args = FfmpegArgs.VideoCapture(new Rectangle(0, 0, 1280, 720), null, 30, 23, "o.mp4");
            Assert.DoesNotContain("-audio_buffer_size", Join(args));
        }

        [Fact]
        public void VideoCapture_evenizes_odd_dimensions()
        {
            var args = FfmpegArgs.VideoCapture(new Rectangle(0, 0, 1921, 1081), null, 30, 23, "o.mp4");
            Assert.Contains("1920x1080", Join(args));
        }

        [Fact]
        public void VideoCapture_uses_given_fps_and_crf()
        {
            var args = FfmpegArgs.VideoCapture(new Rectangle(0, 0, 640, 480), null, 60, 18, "o.mp4");
            string s = Join(args);
            Assert.Contains("-framerate 60", s);
            Assert.Contains("-crf 18", s);
        }

        // ---- region clamp + pad to exact size (issue #69, AC4) ------------

        [Fact]
        public void VideoCapture_region_that_fits_desktop_grabs_it_whole_without_padding()
        {
            // A region fully inside the desktop must produce today's exact args: grab == request, no pad.
            var desktop = new Rectangle(0, 0, 3840, 2160);
            var args = FfmpegArgs.VideoCapture(new Rectangle(0, 0, 1080, 1080), null, 30, 23, "o.mp4", desktop);
            string s = Join(args);
            Assert.Contains("-video_size 1080x1080", s);
            Assert.Contains("-offset_x 0", s);
            Assert.DoesNotContain("-vf", s);
            Assert.DoesNotContain("pad=", s);
        }

        [Fact]
        public void VideoCapture_vertical_taller_than_desktop_grabs_the_fit_and_pads_to_exact_size()
        {
            // AC4 core: 1080x1920 vertical on a desktop only ~1848 tall. gdigrab grabs the 1848-tall
            // slice that fits; ffmpeg pads it back to EXACTLY 1080x1920 (black fill for the shortfall).
            var desktop = new Rectangle(0, -5, 3840, 1853); // bottom = 1848 (this machine's layout)
            var args = FfmpegArgs.VideoCapture(new Rectangle(420, 0, 1080, 1920), null, 30, 23, "o.mp4", desktop);
            string s = Join(args);
            // Grab is clamped to what fits (height 1848, not 1920) so gdigrab can open the input.
            Assert.Contains("-video_size 1080x1848", s);
            Assert.Contains("-offset_x 420", s);
            Assert.Contains("-offset_y 0", s);
            // Output is padded to the exact requested 1080x1920, content anchored top-left of the region.
            Assert.Contains("-vf pad=1080:1920:0:0:black", s);
        }

        [Fact]
        public void VideoCapture_region_off_the_left_edge_pads_with_a_positive_x_offset()
        {
            // Region starts left of the desktop: grab the on-screen part, place it at the matching
            // offset inside the exact-size canvas so the framing stays true.
            var desktop = new Rectangle(0, 0, 1920, 1080);
            var args = FfmpegArgs.VideoCapture(new Rectangle(-100, 0, 1080, 1080), null, 30, 23, "o.mp4", desktop);
            string s = Join(args);
            Assert.Contains("-video_size 980x1080", s); // 1080 - 100 off-screen = 980 grabbed
            Assert.Contains("-offset_x 0", s);
            Assert.Contains("-vf pad=1080:1080:100:0:black", s);
        }

        [Fact]
        public void VideoCapture_region_not_overlapping_desktop_throws()
        {
            var desktop = new Rectangle(0, 0, 1920, 1080);
            Assert.Throws<UsageException>(() =>
                FfmpegArgs.VideoCapture(new Rectangle(5000, 0, 640, 480), null, 30, 23, "o.mp4", desktop));
        }

        [Fact]
        public void VideoCapture_null_desktop_grabs_region_as_is()
        {
            // No bounds constraint (tests / guaranteed-fit callers): grab the region unchanged, no pad.
            var args = FfmpegArgs.VideoCapture(new Rectangle(420, 0, 1080, 1920), null, 30, 23, "o.mp4", null);
            string s = Join(args);
            Assert.Contains("-video_size 1080x1920", s);
            Assert.DoesNotContain("pad=", s);
        }

        [Fact]
        public void ExtractWav_targets_16k_mono()
        {
            var args = FfmpegArgs.ExtractWav("in.mp4", "out.wav");
            string s = Join(args);
            Assert.Contains("-ar 16000", s);
            Assert.Contains("-ac 1", s);
            Assert.Contains("-vn", s);
            Assert.EndsWith("out.wav", s);
        }

        [Fact]
        public void SceneExtract_uses_threshold_and_pattern()
        {
            var args = FfmpegArgs.SceneExtract("in.mp4", 0.4, "shots/frame_%03d.png");
            string s = Join(args);
            Assert.Contains("select='gt(scene,0.4)'", s);
            Assert.Contains("shots/frame_%03d.png", s);
        }

        [Fact]
        public void IntervalExtract_converts_seconds_to_fps()
        {
            // 1 frame every 5s -> fps=0.2
            var args = FfmpegArgs.IntervalExtract("in.mp4", 5, "shots/frame_%03d.png");
            string s = Join(args);
            Assert.Contains("fps=0.2", s);
            Assert.Contains("shots/frame_%03d.png", s);
        }

        [Fact]
        public void IntervalExtract_handles_one_second()
        {
            var args = FfmpegArgs.IntervalExtract("in.mp4", 1, "f_%03d.png");
            Assert.Contains("fps=1", Join(args));
        }

        // Regression, issue #136. ffmpeg REMOVED -vsync in 9.0 and the bundled build is 9.0, so
        // passing it aborts the process before any work with "Unrecognized option 'vsync'". That
        // killed key-frame extraction and took the whole transcription pass with it - a 114-minute
        // recording produced no transcript at all. -fps_mode is the replacement.

        [Fact]
        public void IntervalExtract_uses_fps_mode_not_the_removed_vsync()
        {
            string s = Join(FfmpegArgs.IntervalExtract("in.mp4", 5, "shots/frame_%03d.png"));
            Assert.Contains("-fps_mode vfr", s);
            Assert.DoesNotContain("-vsync", s);
        }

        [Fact]
        public void SceneExtract_uses_fps_mode_not_the_removed_vsync()
        {
            string s = Join(FfmpegArgs.SceneExtract("in.mp4", 0.4, "shots/frame_%03d.png"));
            Assert.Contains("-fps_mode vfr", s);
            Assert.DoesNotContain("-vsync", s);
        }

        [Fact]
        public void GenerateTone_builds_lavfi_sine()
        {
            var s = Join(FfmpegArgs.GenerateTone(440, 5, 0.5, "tone.wav"));
            Assert.Contains("lavfi", s);
            Assert.Contains("sine=frequency=440", s);
            Assert.Contains("volume=0.5", s);
            Assert.EndsWith("tone.wav", s);
        }

        // All mic processing on, with a model path so the arnndn stage can be built.
        private static AgentEyes.AudioMixOptions FullOpts() => new()
        {
            MicGain = 1.0,
            SystemGain = 0.7,
            NoiseGate = true,
            // The threshold is measured from the capture, so a chain can only be built for options
            // that have been calibrated. 0.02 stands in for whatever a measurement returned.
            GateThresholdLinear = 0.02,
            GateCalibrated = true,
            MicChannels = 1,      // measured by AudioMix.Prepare in the product (#128 round two, D7)
            RnnoiseModelPath = @"C:\Users\u\AppData\Local\AgentEyes\models\bd.rnnn",
        };

        [Fact]
        public void MixTwoWav_has_full_clean_voice_chain_and_amix()
        {
            var s = Join(FfmpegArgs.MixTwoWav("mic.wav", "sys.wav", "out.wav", FullOpts()));
            Assert.Contains("arnndn=m='C\\:/Users/u/AppData/Local/AgentEyes/models/bd.rnnn'", s);
            Assert.Contains("agate=threshold=0.02", s);
            Assert.Contains("speechnorm=", s);
            Assert.Contains("volume=1", s);          // mic gain
            Assert.Contains("volume=0.7", s);        // system gain
            Assert.Contains("amix=inputs=2", s);
            Assert.Contains("normalize=0", s);
            Assert.Contains("alimiter=", s);         // safety limiter after the mix
            Assert.EndsWith("out.wav", s);
        }

        [Fact]
        public void MixTwoWav_chain_is_in_obs_order_denoise_gate_level_volume()
        {
            var s = Join(FfmpegArgs.MixTwoWav("mic.wav", "sys.wav", "out.wav", FullOpts()));
            int denoise = s.IndexOf("arnndn"), gate = s.IndexOf("agate"),
                level = s.IndexOf("speechnorm"), vol = s.IndexOf("volume=1");
            Assert.True(denoise < gate && gate < level && level < vol);
        }

        [Fact]
        public void MixTwoWav_without_gate_omits_agate()
        {
            var o = FullOpts(); o.NoiseGate = false;
            var s = Join(FfmpegArgs.MixTwoWav("mic.wav", "sys.wav", "out.wav", o));
            Assert.DoesNotContain("agate", s);
            Assert.Contains("amix=inputs=2", s);
        }

        [Fact]
        public void MixTwoWav_without_denoise_and_level_omits_those_stages()
        {
            var o = FullOpts(); o.NoiseSuppression = false; o.VoiceLeveling = false;
            var s = Join(FfmpegArgs.MixTwoWav("mic.wav", "sys.wav", "out.wav", o));
            Assert.DoesNotContain("arnndn", s);
            Assert.DoesNotContain("speechnorm", s);
            Assert.Contains("agate", s);
        }

        [Fact]
        public void MixTwoWav_suppression_without_model_path_throws()
        {
            var o = FullOpts(); o.RnnoiseModelPath = null;
            Assert.Throws<AgentEyes.UsageException>(
                () => FfmpegArgs.MixTwoWav("mic.wav", "sys.wav", "out.wav", o));
        }

        // ---- the two-pass video mux (issue #136) --------------------------
        //
        // These three replaced MuxVideoMixMicSystem / FilterVideoMic / MuxVideoAddSystem, which each
        // paired "-c:v copy" with a filter graph in ONE command - the shape that deadlocks on macOS.
        // FfmpegMuxShapeTests holds the invariant; these pin what each half actually emits.

        [Fact]
        public void MixMicSystemToWav_mixes_mic_and_system_into_the_intermediate_with_no_video()
        {
            var s = Join(FfmpegArgs.MixMicSystemToWav("raw.mp4", "sys.wav", "audio_processed.wav", FullOpts()));
            Assert.Contains("amix=inputs=2", s);
            Assert.Contains("alimiter=", s);
            Assert.Contains("-c:a pcm_f32le", s);
            Assert.DoesNotContain("0:v", s);          // no video stream in the audio pass
            Assert.DoesNotContain("copy", s);
            Assert.EndsWith("audio_processed.wav", s);
        }

        [Fact]
        public void FilterMicToWav_filters_the_mic_into_the_intermediate_without_amix()
        {
            var s = Join(FfmpegArgs.FilterMicToWav("raw.mp4", "audio_processed.wav", FullOpts()));
            Assert.Contains("arnndn", s);
            Assert.Contains("speechnorm", s);
            Assert.Contains("alimiter=", s);
            Assert.Contains("-c:a pcm_f32le", s);
            Assert.DoesNotContain("amix", s);         // single source, nothing to mix
            Assert.DoesNotContain("0:v", s);
            Assert.EndsWith("audio_processed.wav", s);
        }

        [Fact]
        public void FilterSystemToWav_applies_the_system_gain_and_nothing_else()
        {
            var s = Join(FfmpegArgs.FilterSystemToWav("sys.wav", "audio_processed.wav", 0.8));
            Assert.Contains("[0:a]volume=0.8[a]", s);
            Assert.DoesNotContain("amix", s);         // no mic to mix
            Assert.DoesNotContain("0:v", s);
            Assert.Contains("-c:a pcm_f32le", s);
        }

        [Fact]
        public void MuxVideoWithProcessedAudio_copies_the_video_and_carries_no_filter_graph()
        {
            var s = Join(FfmpegArgs.MuxVideoWithProcessedAudio("raw.mp4", "audio_processed.wav", "final.mp4"));
            Assert.Contains("-map 0:v", s);
            Assert.Contains("-c:v copy", s);
            Assert.Contains("-map 1:a", s);
            Assert.Contains("-c:a aac", s);
            // The whole point: the audio arrives finished, so there is no graph to race the copy.
            Assert.DoesNotContain("-filter_complex", s);
            Assert.DoesNotContain("arnndn", s);
            Assert.DoesNotContain("speechnorm", s);
            // The container is named, not guessed from the extension - this pass writes a temp path
            // that is renamed into place, and ffmpeg refuses an extension it does not know (#136).
            Assert.Contains("-f mp4", s);
            Assert.EndsWith("final.mp4", s);
        }

        // ---- subtitle burn-in (issue #102) --------------------------------

        [Fact]
        public void BurnSubtitles_applies_subtitles_filter_with_escaped_path_and_default_style()
        {
            var args = FfmpegArgs.BurnSubtitles(
                @"C:\rec\recording.mp4", @"C:\rec\transcript.tr.vtt", @"C:\rec\recording.tr.subtitled.mp4");
            string s = Join(args);
            // libass subtitles filter references the VTT with a filtergraph-escaped path
            // (forward slashes, ':' escaped), single-quoted.
            Assert.Contains("subtitles='C\\:/rec/transcript.tr.vtt'", s);
            // documented default style (issue #102 A1): white Arial with black outline, bottom-centered.
            Assert.Contains("force_style='FontName=Arial,FontSize=24", s);
            Assert.Contains("PrimaryColour=&H00FFFFFF", s);
            Assert.Contains("OutlineColour=&H00000000", s);
            Assert.Contains("Alignment=2", s);
            Assert.Contains("MarginV=30", s);
            Assert.EndsWith("recording.tr.subtitled.mp4", s);
        }

        [Fact]
        public void BurnSubtitles_reencodes_video_and_copies_audio()
        {
            var args = FfmpegArgs.BurnSubtitles("in.mp4", "sub.vtt", "out.mp4", crf: 20);
            string s = Join(args);
            Assert.Contains("-c:v libx264", s);   // video must be re-encoded to burn the overlay
            Assert.Contains("-crf 20", s);        // honors the given quality
            Assert.Contains("-c:a copy", s);      // audio track preserved unchanged
            Assert.Contains("-i in.mp4", s);
        }

        [Fact]
        public void ToCommandLine_quotes_args_with_spaces()
        {
            var cmd = FfmpegArgs.ToCommandLine("ffmpeg.exe", new[] { "-i", "audio=My Mic" });
            Assert.Contains("\"audio=My Mic\"", cmd);
        }

        // ---- camera capture (issue #28) --------------------------------------

        [Fact]
        public void CameraCapture_OpensTheNamedDshowVideoDevice()
        {
            var args = FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "camera.mp4");
            string s = Join(args);
            Assert.Contains("-f dshow", s);
            Assert.Contains("video=HD Webcam", args);
            Assert.Contains("-framerate 30", s);
            Assert.EndsWith("camera.mp4", s);
        }

        [Fact]
        public void CameraCapture_HasNoAudioInputAndNoAudioCodec()
        {
            // Decision 1: camera.mp4 is video-only - all audio stays on recording.mp4. Three
            // independent ways an audio track could get in, and all three are asserted absent, plus
            // the explicit -an that keeps it that way.
            var args = FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "camera.mp4");
            string s = Join(args);
            Assert.DoesNotContain("audio=", s);
            Assert.DoesNotContain("-c:a", s);
            Assert.DoesNotContain("-b:a", s);
            Assert.Contains("-an", args);
        }

        [Fact]
        public void CameraCapture_DoesNotPinAResolution()
        {
            // Assumption A2: the camera's OWN default resolution is used. Pinning -video_size makes
            // the dshow input fail outright on a camera that does not offer that exact mode, which
            // would turn a working camera into a failed start.
            var args = FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "camera.mp4");
            Assert.DoesNotContain("-video_size", Join(args));
        }

        [Fact]
        public void CameraCapture_EncodesLikeTheScreenVideo()
        {
            // Assumption A3: same encoder settings as VideoCapture, so the two files cut together.
            var camera = Join(FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "camera.mp4"));
            var screen = Join(FfmpegArgs.VideoCapture(new Rectangle(0, 0, 1280, 720), null, 30, 23, "recording.mp4"));
            foreach (string setting in new[] { "-c:v libx264", "-preset veryfast", "-pix_fmt yuv420p", "-crf 23" })
            {
                Assert.Contains(setting, camera);
                Assert.Contains(setting, screen);
            }
        }

        [Fact]
        public void CameraCapture_HonorsTheRequestedFrameRateAndQuality()
        {
            var args = Join(FfmpegArgs.CameraCapture("HD Webcam", 15, 28, "camera.mp4"));
            Assert.Contains("-framerate 15", args);
            Assert.Contains("-crf 28", args);
        }

        [Fact]
        public void CameraCapture_PassesNoInputQueueOption_FfmpegNineOneRejectsIt()
        {
            // Issue #260: this was "-thread_queue_size 1024", which ffmpeg 9.1 refuses on an input.
            Assert.DoesNotContain("-thread_queue_size", Join(FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "camera.mp4")));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void CameraCapture_WithoutADeviceName_Throws(string? name)
        {
            // No silent fallback to "the first camera": a capture with no device named is a bug in
            // the caller, and it says so instead of filming something nobody asked for.
            Assert.Throws<UsageException>(() => FfmpegArgs.CameraCapture(name!, 30, 23, "camera.mp4"));
        }

        [Fact]
        public void CameraCapture_QuotesTheDeviceNameOnTheCommandLine()
        {
            string cmd = FfmpegArgs.ToCommandLine(
                "ffmpeg.exe", FfmpegArgs.CameraCapture("Logitech BRIO 4K", 30, 23, "camera.mp4"));
            Assert.Contains("\"video=Logitech BRIO 4K\"", cmd);
        }

        // ---- the HUD live preview tap (issue #33) ----------------------------

        [Fact]
        public void PreviewOutput_GoesToStdoutAndNeverToAFile()
        {
            // THE MEASURED HAZARD THIS ENCODES. On 2026-08-28 the obvious implementation - giving
            // ffmpeg the preview as an image2 FILE output - was run and timed: removing the preview
            // directory mid-run made the muxer fail and ffmpeg terminated the WHOLE process, cutting
            // a 15-second recording to 5.1 seconds. A pipe cannot do that, because AgentEyes drains
            // it and any failure downstream of the drain costs a picture rather than the recording.
            //
            // So this is not a style assertion. "pipe:1, and no file muxer" is the property that
            // keeps the preview subordinate to the recording (AC10), and it is pinned here.
            var preview = FfmpegArgs.PreviewOutput();
            string s = Join(preview);

            Assert.Equal("pipe:1", preview[preview.Count - 1]);
            Assert.Contains("-f mjpeg", s);
            Assert.DoesNotContain("image2", s);
            Assert.DoesNotContain(".jpg", s);
            // Without this the raw MJPEG muxer buffers whole frames before anything reaches the
            // pipe, and a monitor that lags is a monitor that lies about what is being recorded.
            Assert.Contains("-flush_packets 1", s);
            // Input 0's video explicitly (a recording with a microphone has a second input), and no
            // audio: the preview is a picture.
            Assert.Contains("-map 0:v", s);
            Assert.Contains("-an", preview);

            // The filter chain is the AC9 measurement, not a formatting preference: fps decimation
            // FIRST so ten frames a second are scaled rather than thirty, point sampling for the
            // quarter-size downscale, and 4:2:0 into the JPEG encoder. Measured on 2026-08-28 at
            // 1920x1080/30fps over 30 seconds - control drops 4/1/5, this shape 1/0/0, and the
            // scale-then-decimate shape it replaced 19/27/37.
            Assert.Contains($"fps={FfmpegArgs.PreviewFps}", s);
            Assert.Contains($"scale=-2:{FfmpegArgs.PreviewHeight}", s);
            Assert.Contains("flags=neighbor", s);
            Assert.Contains("-pix_fmt yuvj420p", s);
            // The decimation must come BEFORE the scale, or two thirds of the scaling work is done
            // and thrown away.
            Assert.True(FfmpegArgs.PreviewFilter.IndexOf("fps=", System.StringComparison.Ordinal)
                        < FfmpegArgs.PreviewFilter.IndexOf("scale=", System.StringComparison.Ordinal),
                "the fps filter must precede the scale filter: " + FfmpegArgs.PreviewFilter);
        }

        [Fact]
        public void PreviewDefaults_AreAMonitorAndNotAViewfinder()
        {
            // Assumption C2, and the bound behind AC9: roughly 480x270 at 10-15 fps.
            Assert.Equal(270, FfmpegArgs.PreviewHeight);
            Assert.InRange(FfmpegArgs.PreviewFps, 10, 15);
        }

        [Fact]
        public void VideoCapture_WithoutAPreview_IsExactlyWhatItWasBefore()
        {
            // AC11: with the preview never enabled the recording is identical in shape to what it
            // was. The command line is where that starts, so the two forms are compared directly
            // rather than each being described separately.
            var withoutFlag = FfmpegArgs.VideoCapture(new Rectangle(0, 0, 1920, 1080), "My Mic", 30, 23, "out.mp4");
            var explicitlyOff = FfmpegArgs.VideoCapture(
                new Rectangle(0, 0, 1920, 1080), "My Mic", 30, 23, "out.mp4", null, previewStream: false);

            Assert.Equal(withoutFlag, explicitlyOff);
            Assert.DoesNotContain("pipe:1", Join(withoutFlag));
            Assert.Equal("out.mp4", withoutFlag[withoutFlag.Count - 1]);
        }

        [Fact]
        public void VideoCapture_WithAPreview_KeepsTheRecordingAsOutputZero()
        {
            // The preview is a SECOND output appended after the recording's, so recording.mp4 stays
            // output #0 - which is what the camera recorder's open probe watches for, and what every
            // existing ffmpeg-log expectation is written against.
            var args = FfmpegArgs.VideoCapture(
                new Rectangle(0, 0, 1920, 1080), "My Mic", 30, 23, "out.mp4", null, previewStream: true);

            int recording = args.IndexOf("out.mp4");
            int preview = args.IndexOf("pipe:1");
            Assert.True(recording >= 0, "the recording output is missing");
            Assert.True(preview > recording, "the preview output must come after the recording's");
            Assert.EndsWith(Join(FfmpegArgs.PreviewOutput()), Join(args));
        }

        [Fact]
        public void CameraCapture_WithoutAPreview_IsExactlyWhatItWasBefore()
        {
            var withoutFlag = FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "camera.mp4");
            var explicitlyOff = FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "camera.mp4", previewStream: false);

            Assert.Equal(withoutFlag, explicitlyOff);
            Assert.DoesNotContain("pipe:1", Join(withoutFlag));
            Assert.Equal("camera.mp4", withoutFlag[withoutFlag.Count - 1]);
        }

        [Fact]
        public void CameraCapture_WithAPreview_StillOpensTheDeviceExactlyOnce()
        {
            // Assumption C1, in the only place it can be checked without a webcam: the preview adds
            // an OUTPUT, never a second input. One "-i", one "-f dshow", one device open - which is
            // why the preview cannot take the camera away from the recording.
            var args = FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "camera.mp4", previewStream: true);

            Assert.Single(args.FindAll(a => a == "-i"));
            Assert.Single(args.FindAll(a => a == "dshow"));
            Assert.Single(args.FindAll(a => a == "video=HD Webcam"));

            int cameraFile = args.IndexOf("camera.mp4");
            int preview = args.IndexOf("pipe:1");
            Assert.True(cameraFile >= 0, "camera.mp4 is missing");
            Assert.True(preview > cameraFile, "the preview output must come after camera.mp4");
        }

        [Fact]
        public void CameraCapture_WithAPreview_LeavesCameraMp4sOwnEncodingAlone()
        {
            // The preview must not change what camera.mp4 IS. Everything issue #28 pinned about the
            // recorded file is still true with the tap attached.
            var args = FfmpegArgs.CameraCapture("HD Webcam", 30, 23, "camera.mp4", previewStream: true);
            string upToTheRecording = Join(args.GetRange(0, args.IndexOf("camera.mp4") + 1));

            Assert.Contains("-c:v libx264", upToTheRecording);
            Assert.Contains("-preset veryfast", upToTheRecording);
            Assert.Contains("-pix_fmt yuv420p", upToTheRecording);
            Assert.Contains("-crf 23", upToTheRecording);
            Assert.Contains("-framerate 30", upToTheRecording);
            Assert.DoesNotContain("-video_size", upToTheRecording);
        }
    }
}
