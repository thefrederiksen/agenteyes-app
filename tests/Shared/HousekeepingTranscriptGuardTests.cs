using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgentEyes;
using AgentEyes.Housekeeping;
using Xunit;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Issue #243: the large-file age (KeepVideoDays, 7 days) expires a recording's large files ONLY
    /// when the recording has a usable transcript. A recording with audio and no usable transcript is
    /// kept whole and reported as skipped; a recording with no audio is cleaned as before; the
    /// whole-recording age (365 days) is unchanged.
    ///
    /// Compiled into all three suites (Windows, Linux, macOS) because the planner and the runner are
    /// platform-neutral and the library that would have lost 12.2 GB on the first pass is a Mac's.
    /// The planner tests are pure; the Run tests fabricate recordings in a temp folder and never touch
    /// a real library.
    /// </summary>
    public sealed class HousekeepingTranscriptGuardTests : IDisposable
    {
        private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        private readonly string _root;

        public HousekeepingTranscriptGuardTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "agenteyes-243-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        // ---- the planner, pure ------------------------------------------------------------------

        /// <summary>A native screen recording with microphone audio.</summary>
        private static Manifest AudioVideo(Action<Manifest>? tweak = null)
        {
            var m = new Manifest
            {
                Mode = "video",
                CreatedUtc = Now.AddDays(-8).ToString("o"),
                Microphone = "Microphone (USB Audio)",
                VideoFile = "recording.mp4",
                Transcript = "transcript.json",
                Files = new List<string> { "recording.mp4", "system.original.wav" },
                OriginalFiles = new List<string> { "system.original.wav" },
                Shots = new List<Manifest.ShotEntry> { new() { File = "shots/00m12s.png", OffsetSeconds = 12 } },
            };
            tweak?.Invoke(m);
            return m;
        }

        private static Dictionary<string, long> Disk(bool transcript = true, long transcriptBytes = 4_000)
        {
            var d = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
            {
                ["manifest.json"] = 2_000,
                ["thumb.jpg"] = 20_000,
                ["recording.mp4"] = 90_000_000,
                ["system.original.wav"] = 40_000_000,
                ["audio_16k.wav"] = 5_000_000,
                ["raw.mp4.ffmpeg.log"] = 900_000,
                ["shots/00m12s.png"] = 300_000,
                ["shots/frame_001.png"] = 200_000,
            };
            if (transcript) d["transcript.json"] = transcriptBytes;
            return d;
        }

        [Fact]
        public void For_AudioWithUsableTranscript_8Days_ExpiresLargeFiles()
        {
            var steps = HousekeepingPlan.For(AudioVideo(), Disk(), 8, new HousekeepingSettings(), true, out string? skip);

            Assert.Null(skip);
            Assert.Contains(steps, s => s.Kind == HousekeepingKind.ExpireRecording && s.File == "recording.mp4");
            Assert.Contains(steps, s => s.Kind == HousekeepingKind.DeletePreservedOriginal);
            Assert.Contains(steps, s => s.Kind == HousekeepingKind.DeleteScreenshots);
            Assert.DoesNotContain(steps, s => s.File == "transcript.json");
        }

        [Fact]
        public void For_AudioNoTranscriptFile_8Days_KeptWholeWithReason()
        {
            var steps = HousekeepingPlan.For(AudioVideo(), Disk(transcript: false), 8, new HousekeepingSettings(), false, out string? skip);

            Assert.Empty(steps);
            Assert.Equal("no transcript yet - large files kept", skip);
        }

        [Fact]
        public void For_AudioTranscriptNotNamedInManifest_8Days_KeptWholeWithReason()
        {
            // The Mac's shape: a transcription that never produced anything leaves Transcript unset.
            var steps = HousekeepingPlan.For(AudioVideo(m => m.Transcript = null), Disk(), 8, new HousekeepingSettings(), true, out string? skip);

            Assert.Empty(steps);
            Assert.Equal(HousekeepingPlan.NoTranscriptYetReason, skip);
        }

        [Fact]
        public void For_AudioTranscriptZeroBytes_8Days_KeptWholeWithReason()
        {
            var steps = HousekeepingPlan.For(AudioVideo(), Disk(transcriptBytes: 0), 8, new HousekeepingSettings(), false, out string? skip);

            Assert.Empty(steps);
            Assert.Equal(HousekeepingPlan.NoTranscriptYetReason, skip);
        }

        [Fact]
        public void For_AudioTranscriptWhitespaceOnly_8Days_KeptWholeWithReason()
        {
            // The file has bytes, but the caller read it and found only whitespace.
            var steps = HousekeepingPlan.For(AudioVideo(), Disk(transcriptBytes: 6), 8, new HousekeepingSettings(), false, out string? skip);

            Assert.Empty(steps);
            Assert.Equal(HousekeepingPlan.NoTranscriptYetReason, skip);
        }

        [Fact]
        public void For_AudioNoTranscript_366Days_DeletedWhole()
        {
            var disk = Disk(transcript: false);

            var steps = HousekeepingPlan.For(AudioVideo(), disk, 366, new HousekeepingSettings(), false, out string? skip);

            Assert.Null(skip);
            var step = Assert.Single(steps);
            Assert.Equal(HousekeepingKind.DeleteRecording, step.Kind);
            Assert.Equal(disk.Values.Sum(), step.Bytes);
        }

        [Fact]
        public void For_AudioNoTranscript_KeepMarked_StillPinned()
        {
            var steps = HousekeepingPlan.For(AudioVideo(m => m.Keep = true), Disk(transcript: false), 8, new HousekeepingSettings(), false, out string? skip);

            Assert.Empty(steps);
            Assert.Equal("pinned: manifest Keep is true", skip);
        }

        [Fact]
        public void For_AudioNoTranscript_YoungerThanLargeFileAge_IsNotSkipped()
        {
            // Before the large-file age there is nothing to guard: no skip reason, and the transcriber's
            // input is kept because there is no transcript.
            var steps = HousekeepingPlan.For(AudioVideo(), Disk(transcript: false), 3, new HousekeepingSettings(), false, out string? skip);

            Assert.Null(skip);
            Assert.DoesNotContain(steps, s => s.Kind == HousekeepingKind.DeleteDerived);
            Assert.DoesNotContain(steps, s => s.Kind == HousekeepingKind.ExpireRecording);
        }

        [Fact]
        public void For_AudioEmptyTranscript_KeepsTheTranscriberInput()
        {
            // Tier 0 keys off the same usable-transcript rule: a blank transcript does not prove the
            // transcriber's input was consumed.
            var steps = HousekeepingPlan.For(AudioVideo(), Disk(transcriptBytes: 0), 1, new HousekeepingSettings(), false, out _);

            Assert.DoesNotContain(steps, s => s.Kind == HousekeepingKind.DeleteDerived);
        }

        [Fact]
        public void For_AudioNoTranscript_AgeAdvancedByCeiling_StillKept()
        {
            // The footprint ceiling may age a recording forward, but it cannot take the video of a
            // recording that has nothing readable to fall back to.
            var steps = HousekeepingPlan.For(AudioVideo(), Disk(transcript: false), 7, new HousekeepingSettings(), false,
                out string? skip, trueAgeDays: 2);

            Assert.Empty(steps);
            Assert.Equal(HousekeepingPlan.NoTranscriptYetReason, skip);
        }

        [Fact]
        public void For_AudioNoTranscript_PendingExpiry_StillKept()
        {
            // An expiry a pre-#243 pass left half done is not completed for a recording with no transcript.
            var m = AudioVideo(x => x.PendingExpiry = new List<string> { "recording.mp4" });

            var steps = HousekeepingPlan.For(m, Disk(transcript: false), 3, new HousekeepingSettings(), false, out string? skip);

            Assert.Empty(steps);
            Assert.Equal(HousekeepingPlan.NoTranscriptYetReason, skip);
        }

        [Fact]
        public void For_AudioRecordingNoTranscript_8Days_KeptWhole()
        {
            var m = new Manifest { Mode = "audio", AudioFile = "audio.wav", Microphone = "Mic", CreatedUtc = Now.AddDays(-8).ToString("o") };
            var disk = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { ["manifest.json"] = 500, ["audio.wav"] = 9_000_000 };

            var steps = HousekeepingPlan.For(m, disk, 8, new HousekeepingSettings(), false, out string? skip);

            Assert.Empty(steps);
            Assert.Equal(HousekeepingPlan.NoTranscriptYetReason, skip);
        }

        [Fact]
        public void For_ShotRecording_8Days_IsNotHeldByTheGuard()
        {
            // A screenshot recording has no audio, so the guard never names it. Its plan is what it was
            // before #243: the Mode "shot" PNG is the recording and goes only with the whole-recording
            // age (Review Gate on PR #236).
            var m = new Manifest { Mode = "shot", CreatedUtc = Now.AddDays(-8).ToString("o"), Files = new List<string> { "region_200x100.png" } };
            var disk = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { ["manifest.json"] = 500, ["region_200x100.png"] = 80_000 };

            var steps = HousekeepingPlan.For(m, disk, 8, new HousekeepingSettings(), false, out string? skip);

            Assert.Null(skip);
            Assert.Empty(steps);
            Assert.Equal(HousekeepingKind.DeleteRecording,
                Assert.Single(HousekeepingPlan.For(m, disk, 366, new HousekeepingSettings(), false, out _)).Kind);
        }

        [Fact]
        public void For_VideoWithNoAudioSource_8Days_ExpiresWithoutATranscript()
        {
            var m = AudioVideo(x => { x.Microphone = null; x.Transcript = null; });

            var steps = HousekeepingPlan.For(m, Disk(transcript: false), 8, new HousekeepingSettings(), false, out string? skip);

            Assert.Null(skip);
            Assert.Contains(steps, s => s.Kind == HousekeepingKind.ExpireRecording && s.File == "recording.mp4");
            Assert.Contains(steps, s => s.Kind == HousekeepingKind.DeleteScreenshots);
        }

        [Theory]
        [InlineData("shot", null, null, false, null, false)]
        [InlineData("video", null, null, false, "recording.mp4", false)]
        [InlineData("video", "", "  ", false, "recording.mp4", false)]
        [InlineData("video", "(system)", null, false, "recording.mp4", true)]
        [InlineData("video", "Mic + (system)", null, false, "recording.mp4", true)]
        [InlineData("video", null, null, true, "TeamsMeeting.mp4", true)]   // imported: audio is in the source
        [InlineData("video", null, null, false, "../bare.mp4", true)]       // Package-synthesized bare video
        [InlineData("audio", "Mic", "audio.wav", false, null, true)]
        [InlineData("camera-mic-no-screen", "Mic", null, false, "recording.mp4", true)]
        [InlineData("", null, null, false, null, true)]                     // unknown: treated as HAS audio
        [InlineData("something-new", null, null, false, "recording.mp4", true)]
        public void HasAudioToTranscribe_Rule(string mode, string? mic, string? audioFile, bool imported, string? videoFile, bool expected)
        {
            var m = new Manifest { Mode = mode, Microphone = mic, AudioFile = audioFile, Imported = imported, VideoFile = videoFile };

            Assert.Equal(expected, HousekeepingPlan.HasAudioToTranscribe(m));
        }

        // The real file shape: Package.WriteTranscript serializes List<TranscriptSegment> with default
        // (PascalCase) names. Review Gate round 1 on PR #245: judge the content, not the bytes.
        private const string SpokenTranscript =
            "[{\"StartSeconds\":0,\"EndSeconds\":2.5,\"Text\":\"hello from the recording\"}]";
        private const string SilentTranscript =
            "[{\"StartSeconds\":0,\"EndSeconds\":4.2,\"Text\":\"\"}]";

        [Theory]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("   \r\n\t ", false)]
        [InlineData("[]", false)]                                                     // no segments
        [InlineData("{\"segments\":[]}", false)]                                      // not the transcript shape
        [InlineData("[{\"StartSeconds\":0,\"EndSeconds\":4.2,\"Text\":\"\"}]", false)]   // silence: one textless segment
        [InlineData("[{\"StartSeconds\":0,\"EndSeconds\":4.2,\"Text\":\"  \\n\\t \"}]", false)] // whitespace text only (JSON-escaped newline and tab)
        [InlineData("[{\"StartSeconds\":0,\"EndSeconds\":1}]", false)]               // Text missing
        [InlineData("hello", false)]                                                  // plain text, not JSON
        [InlineData("[{\"StartSeconds\":0,\"EndSeconds\":1,\"Text\":\"\"},{\"StartSeconds\":1,\"EndSeconds\":2,\"Text\":\"hi\"}]", true)]
        [InlineData("[{\"StartSeconds\":0,\"EndSeconds\":2,\"Text\":\"hello\"}]", true)]
        public void IsUsableTranscriptJson_Rule(string? json, bool expected)
        {
            Assert.Equal(expected, HousekeepingPlan.IsUsableTranscriptJson(json));
        }

        [Fact]
        public void IsUsableTranscriptJson_WhatPackageWritesForSilence_IsNotUsable()
        {
            // The exact file Package.WriteTranscript writes when hosted transcription returns no text.
            var silence = Packaging.Transcriber.ToSegments(new DevThrottle.DevThrottleTranscript { Text = "", DurationSeconds = 4.2 });
            string json = System.Text.Json.JsonSerializer.Serialize(silence, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

            Assert.False(HousekeepingPlan.IsUsableTranscriptJson(json));
        }

        // ---- the runner, on fabricated recordings -----------------------------------------------

        private string Fabricate(string name, int ageDays, string? transcriptText, bool audio = true, bool keep = false,
            string? manifestTranscript = "transcript.json", bool withAudio16k = true)
        {
            string dir = Path.Combine(_root, name);
            Directory.CreateDirectory(dir);
            void Write(string rel, int bytes)
            {
                string p = Path.Combine(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, new byte[bytes]);
            }

            Write("thumb.jpg", 500);
            Write("recording.mp4", 90_000);
            Write("system.original.wav", 70_000);
            Write("raw.mp4.ffmpeg.log", 2_000);
            Write("shots/00m12s.png", 1_000);
            if (withAudio16k) Write("audio_16k.wav", 30_000);
            if (transcriptText is not null) File.WriteAllText(Path.Combine(dir, "transcript.json"), transcriptText);

            ManifestStore.Replace(dir, new Manifest
            {
                Mode = "video",
                Label = name,
                CreatedUtc = Now.AddDays(-ageDays).ToString("o"),
                Microphone = audio ? "Microphone (USB Audio)" : null,
                Transcript = manifestTranscript,
                VideoFile = "recording.mp4",
                Keep = keep,
                TranscribeAttempts = transcriptText is null ? 1 : 0,
                Shots = new List<Manifest.ShotEntry> { new() { File = "shots/00m12s.png", OffsetSeconds = 12 } },
                Files = new List<string> { "recording.mp4", "system.original.wav" },
                OriginalFiles = new List<string> { "system.original.wav" },
            });
            return dir;
        }

        private static List<string> FilesIn(string dir) => Directory
            .EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        private HousekeepingReport Run(bool reportOnly = false) =>
            Housekeeper.Run(_root, new HousekeepingSettings { ReportOnly = reportOnly }, "test", () => false, Now);

        [Fact]
        public void Run_AudioWithTranscript_8Days_LosesLargeFilesKeepsTranscript()
        {
            string dir = Fabricate("ac1", 8, SpokenTranscript);

            Run();

            var after = FilesIn(dir);
            Assert.Contains("transcript.json", after);
            Assert.DoesNotContain("recording.mp4", after);
            Assert.DoesNotContain("system.original.wav", after);
            Assert.DoesNotContain("shots/00m12s.png", after);
        }

        [Theory]
        [InlineData(null)]       // AC2: no transcript file
        [InlineData("")]         // AC3: 0 bytes
        [InlineData("  \r\n ")]  // AC3: whitespace only
        [InlineData(SilentTranscript)]  // AC3: one segment with empty Text (silence, muted mic)
        [InlineData("[]")]              // AC3: no segments
        public void Run_AudioWithoutUsableTranscript_8Days_KeepsEveryFile(string? transcriptText)
        {
            string dir = Fabricate("ac2", 8, transcriptText);
            var before = FilesIn(dir);

            var report = Run();

            Assert.Equal(before, FilesIn(dir));
            var r = Assert.Single(report.Recordings, x => x.Recording == "ac2");
            Assert.Equal("no transcript yet - large files kept", r.Skipped);
            Assert.Empty(r.Steps);
        }

        [Fact]
        public void Run_VideoWithNoAudio_8Days_LosesLargeFiles()
        {
            string dir = Fabricate("noaudio", 8, null, audio: false, manifestTranscript: null);

            Run();

            var after = FilesIn(dir);
            Assert.DoesNotContain("recording.mp4", after);
            Assert.DoesNotContain("shots/00m12s.png", after);
            Assert.Contains("manifest.json", after);
        }

        [Fact]
        public void Run_AudioNoTranscript_366Days_DeletedWhole()
        {
            string dir = Fabricate("ac5", 366, null);

            Run();

            Assert.False(Directory.Exists(dir));
        }

        [Fact]
        public void Run_ReportOnly_MacShapedLibrary_PlansNoLargeFileDeletions()
        {
            // AC6: the Mac's library - every recording 7+ days old, audio, no transcript on disk, and for
            // some the transcriber's input is gone too. A report-only pass must plan nothing for them.
            var dirs = new List<string>();
            for (int i = 0; i < 12; i++)
            {
                dirs.Add(Fabricate($"mac-{i:D2}", 7 + i * 5, null,
                    manifestTranscript: i % 2 == 0 ? "transcript.json" : null,
                    withAudio16k: i % 3 != 0));
            }
            var before = dirs.ToDictionary(d => d, FilesIn);

            var report = Run(reportOnly: true);

            Assert.Equal(12, report.Recordings.Count);
            Assert.All(report.Recordings, r =>
            {
                Assert.Equal(HousekeepingPlan.NoTranscriptYetReason, r.Skipped);
                Assert.Empty(r.Steps);
            });
            Assert.All(dirs, d => Assert.Equal(before[d], FilesIn(d)));
        }
    }
}
