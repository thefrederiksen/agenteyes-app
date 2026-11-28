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
    /// Issue #235: the Storage settings - large files go after 7 days, the whole recording after 365,
    /// both settable; AgentEyes' own captures go with the large files; Keep is never cleaned.
    ///
    /// The planner tests prove the policy at the age boundaries without a disk. The end-to-end tests
    /// run the real <see cref="Housekeeper"/> over FABRICATED recordings in a temp folder - never the
    /// owner's recordings root - with plain bytes standing in for media, so no ffmpeg is started.
    /// </summary>
    public class StorageSettingsTests : IDisposable
    {
        private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        private readonly string _temp;

        public StorageSettingsTests()
        {
            _temp = Path.Combine(Path.GetTempPath(), "agenteyes-storage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temp);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true); }
            catch (IOException) { /* a temp directory that outlives the test is not a test failure */ }
        }

        // ---- fixtures --------------------------------------------------------------------------

        private static Manifest VideoManifest(bool keep = false) => new()
        {
            Mode = "video",
            CreatedUtc = Now.ToString("o"),
            Transcript = "transcript.txt",
            VideoFile = "recording.mp4",
            Keep = keep,
            Files = new List<string> { "recording.mp4", "recording.original.mp4", "system.original.wv" },
            OriginalFiles = new List<string> { "recording.original.mp4", "system.original.wv" },
        };

        private static Dictionary<string, long> VideoDisk() => new(StringComparer.OrdinalIgnoreCase)
        {
            ["manifest.json"] = 2_000,
            ["transcript.txt"] = 3_000,
            ["transcript.json"] = 4_000,
            ["walkthrough.html"] = 5_000,
            ["thumb.jpg"] = 6_000,
            ["recording.mp4"] = 90_000_000,
            ["recording.original.mp4"] = 80_000_000,
            ["system.original.wv"] = 300_000_000,
            ["raw.mp4.ffmpeg.log"] = 41_000,
            ["shots/frame_001.png"] = 500_000,
        };

        private static IReadOnlyList<HousekeepingStep> Plan(Manifest m, Dictionary<string, long> disk, int age,
            HousekeepingSettings? settings = null) =>
            HousekeepingPlan.For(m, disk, age, settings ?? new HousekeepingSettings(), out _);

        // ---- defaults ----------------------------------------------------------------------------

        [Fact]
        public void HousekeepingSettings_Defaults_AreSevenDaysThreeSixtyFiveAndRealDeletion()
        {
            var s = new HousekeepingSettings();

            Assert.True(s.Enabled);
            Assert.False(s.ReportOnly);
            Assert.Equal(7, s.KeepVideoDays);
            Assert.Equal(7, s.PreservedOriginalDays);
            Assert.Equal(365, s.DeleteRecordingDays);
        }

        [Fact]
        public void Config_Defaults_MatchTheOwnersRuling()
        {
            var cfg = new AgentEyes.App.Config();

            Assert.True(cfg.HousekeepingEnabled);
            Assert.False(cfg.HousekeepingReportOnly);
            Assert.Equal(7, cfg.HousekeepingKeepVideoDays);
            Assert.Equal(365, cfg.HousekeepingDeleteRecordingDays);
        }

        // ---- the large-file tier at its boundary (6 / 7 / 8 days) -------------------------------

        [Fact]
        public void Plan_SixDaysOld_TouchesNoLargeFile()
        {
            var steps = Plan(VideoManifest(), VideoDisk(), 6);

            Assert.DoesNotContain(steps, s => s.Kind == HousekeepingKind.ExpireRecording);
            Assert.DoesNotContain(steps, s => s.Kind == HousekeepingKind.DeletePreservedOriginal);
            Assert.DoesNotContain(steps, s => s.Kind == HousekeepingKind.DeleteLog);
            Assert.DoesNotContain(steps, s => s.Kind == HousekeepingKind.DeleteRecording);
        }

        [Theory]
        [InlineData(7)]
        [InlineData(8)]
        public void Plan_AtOrPastTheLargeFileAge_DeletesVideoOriginalsFramesAndLogs(int age)
        {
            var steps = Plan(VideoManifest(), VideoDisk(), age);

            var expire = Assert.Single(steps, s => s.Kind == HousekeepingKind.ExpireRecording);
            Assert.Equal("recording.mp4", expire.File);
            Assert.Equal(90_000_000 + 500_000, expire.Bytes); // the video and the extracted frame
            Assert.Contains(steps, s => s.Kind == HousekeepingKind.DeletePreservedOriginal && s.File == "recording.original.mp4");
            Assert.Contains(steps, s => s.Kind == HousekeepingKind.DeletePreservedOriginal && s.File == "system.original.wv");
            Assert.Contains(steps, s => s.Kind == HousekeepingKind.DeleteLog && s.File == "raw.mp4.ffmpeg.log");
        }

        [Fact]
        public void Plan_PastTheLargeFileAge_NeverNamesATextFile()
        {
            var steps = Plan(VideoManifest(), VideoDisk(), 8);

            foreach (string kept in new[] { "manifest.json", "transcript.txt", "transcript.json", "walkthrough.html", "thumb.jpg" })
                Assert.DoesNotContain(steps, s => s.File == kept);
        }

        [Fact]
        public void Plan_LargeFileAgeBelowThirty_IsNotClampedUpToThirty()
        {
            // The old clamp forced video expiry up to the 30-day preserved-original window.
            var s = new HousekeepingSettings { KeepVideoDays = 7, PreservedOriginalDays = 7 };

            var steps = Plan(VideoManifest(), VideoDisk(), 10, s);

            Assert.Contains(steps, st => st.Kind == HousekeepingKind.ExpireRecording);
        }

        [Fact]
        public void Plan_LargeFileAgeZero_IsNever()
        {
            var s = new HousekeepingSettings { KeepVideoDays = 0, PreservedOriginalDays = 0, DeleteRecordingDays = 0 };

            var steps = Plan(VideoManifest(), VideoDisk(), 400, s);

            Assert.DoesNotContain(steps, st => st.Kind == HousekeepingKind.ExpireRecording);
            Assert.DoesNotContain(steps, st => st.Kind == HousekeepingKind.DeletePreservedOriginal);
            Assert.DoesNotContain(steps, st => st.Kind == HousekeepingKind.DeleteLog);
            Assert.DoesNotContain(steps, st => st.Kind == HousekeepingKind.DeleteRecording);
        }

        [Fact]
        public void Plan_AudioRecordingPastTheLargeFileAge_ExpiresItsAudioFile()
        {
            var m = new Manifest { Mode = "audio", CreatedUtc = Now.ToString("o"), Transcript = "transcript.txt", AudioFile = "audio.wav" };
            var disk = new Dictionary<string, long> { ["audio.wav"] = 2_296_944, ["transcript.txt"] = 882, ["manifest.json"] = 1_662 };

            var expire = Assert.Single(Plan(m, disk, 8), s => s.Kind == HousekeepingKind.ExpireRecording);

            Assert.Equal("audio.wav", expire.File);
            Assert.Equal(2_296_944, expire.Bytes);
        }

        [Fact]
        public void Plan_AudioRecordingSixDaysOld_IsUntouched()
        {
            var m = new Manifest { Mode = "audio", CreatedUtc = Now.ToString("o"), Transcript = "transcript.txt", AudioFile = "audio.wav" };
            var disk = new Dictionary<string, long> { ["audio.wav"] = 2_296_944, ["transcript.txt"] = 882 };

            Assert.Empty(Plan(m, disk, 6));
        }

        [Fact]
        public void KeeperOf_VideoRecordingWithAnAudioFile_IsTheVideoNeverTheAudio()
        {
            var m = new Manifest { Mode = "video", VideoFile = "recording.mp4", AudioFile = "mic.wav" };

            Assert.Equal("recording.mp4", HousekeepingPlan.KeeperOf(m));
        }

        [Fact]
        public void KeeperOf_ExpiredVideoRecording_IsNull()
        {
            var m = new Manifest { Mode = "video", VideoFile = null, AudioFile = "mic.wav" };

            Assert.Null(HousekeepingPlan.KeeperOf(m));
        }

        // ---- the whole-recording tier at its boundary (364 / 365 / 366 days) --------------------

        [Fact]
        public void Plan_364DaysOld_KeepsTheRecording()
        {
            Assert.DoesNotContain(Plan(VideoManifest(), VideoDisk(), 364), s => s.Kind == HousekeepingKind.DeleteRecording);
        }

        [Theory]
        [InlineData(365)]
        [InlineData(366)]
        public void Plan_AtOrPastTheWholeRecordingAge_PlansOneDeleteForTheWholeFolder(int age)
        {
            var disk = VideoDisk();

            var steps = Plan(VideoManifest(), disk, age);

            var only = Assert.Single(steps);
            Assert.Equal(HousekeepingKind.DeleteRecording, only.Kind);
            Assert.Equal(disk.Values.Sum(), only.Bytes);
        }

        [Fact]
        public void Plan_WholeRecordingAgeZero_IsNever()
        {
            var s = new HousekeepingSettings { DeleteRecordingDays = 0 };

            Assert.DoesNotContain(Plan(VideoManifest(), VideoDisk(), 5000, s), st => st.Kind == HousekeepingKind.DeleteRecording);
        }

        [Fact]
        public void Plan_WholeRecordingAge_PendingMux_LeansToKeep()
        {
            var m = VideoManifest();
            m.PendingMux = new Manifest.PendingMuxInfo { Mode = "video", Source = "mic" };

            var steps = HousekeepingPlan.For(m, VideoDisk(), 400, new HousekeepingSettings(), out string? skip);

            Assert.Empty(steps);
            Assert.Contains("deferred mux", skip);
        }

        [Fact]
        public void Plan_WholeRecordingAge_CaptureClaim_LeansToKeep()
        {
            var m = VideoManifest();
            m.CaptureOwner = new Manifest.CaptureOwnerInfo { Host = "x", Pid = 1 };

            var steps = HousekeepingPlan.For(m, VideoDisk(), 400, new HousekeepingSettings(), out string? skip);

            Assert.Empty(steps);
            Assert.Contains("capture claim", skip);
        }

        // ---- Keep ------------------------------------------------------------------------------

        [Theory]
        [InlineData(8)]
        [InlineData(400)]
        public void Plan_KeepRecording_IsUntouchedByBothTiers(int age)
        {
            var steps = HousekeepingPlan.For(VideoManifest(keep: true), VideoDisk(), age, new HousekeepingSettings(), out string? skip);

            Assert.Empty(steps);
            Assert.Contains("pinned", skip);
        }

        // ---- validation (AC3) ------------------------------------------------------------------

        [Theory]
        [InlineData(7, 365)]
        [InlineData(7, 7)]
        [InlineData(7, 0)]
        [InlineData(0, 365)]
        [InlineData(0, 0)]
        [InlineData(10, 400)]
        public void ValidateAges_ValidPair_ReturnsNull(int large, int whole)
        {
            Assert.Null(HousekeepingSettings.ValidateAges(large, whole));
        }

        [Theory]
        [InlineData(7, 5)]
        [InlineData(30, 29)]
        [InlineData(-1, 365)]
        [InlineData(7, -1)]
        public void ValidateAges_WholeBelowLargeOrNegative_ReturnsAMessage(int large, int whole)
        {
            Assert.False(string.IsNullOrWhiteSpace(HousekeepingSettings.ValidateAges(large, whole)));
        }

        // ---- capture files (AC9) ---------------------------------------------------------------

        private static string CaptureName(DateTime local) => CaptureService.FileNameFor(1920, 1080, local);

        [Fact]
        public void TryParseCapture_AgentEyesName_ParsesItsLocalTime()
        {
            Assert.True(HousekeepingCapturePlan.TryParseCapture("AgentEyes_2026-11-20_140501_1920x1080.png", out var t));
            Assert.Equal(new DateTime(2026, 11, 20, 14, 5, 1), t);
        }

        [Theory]
        [InlineData("Screenshot 2026-11-20 140501.png")]
        [InlineData("AgentEyes_2026-11-20_140501_1920x1080.jpg")]
        [InlineData("agenteyes_2026-11-20_140501_1920x1080.png")]
        [InlineData("AgentEyes_2026-11-20_140501_1920x1080.png.bak")]
        [InlineData("Copy of AgentEyes_2026-11-20_140501_1920x1080.png")]
        [InlineData("AgentEyes_2026-13-45_140501_1920x1080.png")]
        [InlineData("AgentEyes_notadate_1920x1080.png")]
        [InlineData("AgentEyes_2026-11-20_140501.png")]
        [InlineData("")]
        public void TryParseCapture_AnyOtherName_IsNotACapture(string name)
        {
            Assert.False(HousekeepingCapturePlan.TryParseCapture(name, out _));
        }

        [Fact]
        public void CapturePlan_AgeBoundary_SixKeptSevenAndEightDeleted()
        {
            var nowLocal = Now.ToLocalTime();
            var files = new Dictionary<string, long>
            {
                [CaptureName(nowLocal.AddDays(-6))] = 100,
                [CaptureName(nowLocal.AddDays(-7))] = 200,
                [CaptureName(nowLocal.AddDays(-8))] = 300,
            };

            var steps = HousekeepingCapturePlan.For(@"C:\pics\AgentEyes", files, nowLocal, new HousekeepingSettings(), out _);

            Assert.Equal(2, steps.Count);
            Assert.All(steps, s => Assert.Equal(HousekeepingKind.DeleteCapture, s.Kind));
            Assert.DoesNotContain(steps, s => s.File == CaptureName(nowLocal.AddDays(-6)));
        }

        [Fact]
        public void CapturePlan_NonAgentEyesFile_IsNeverPlanned()
        {
            var nowLocal = Now.ToLocalTime();
            var files = new Dictionary<string, long>
            {
                ["Screenshot 2025-01-01 120000.png"] = 100,
                ["holiday.jpg"] = 100,
                ["notes.txt"] = 100,
            };

            Assert.Empty(HousekeepingCapturePlan.For(@"C:\pics\AgentEyes", files, nowLocal, new HousekeepingSettings(), out _));
        }

        [Fact]
        public void CapturePlan_TheWindowsScreenshotsFolder_IsRefusedWhateverItHolds()
        {
            var nowLocal = Now.ToLocalTime();
            var files = new Dictionary<string, long> { [CaptureName(nowLocal.AddDays(-30))] = 100 };
            var s = new HousekeepingSettings { ProtectedCaptureFolders = new[] { @"C:\Users\x\Pictures\Screenshots\" } };

            var steps = HousekeepingCapturePlan.For(@"C:\Users\x\Pictures\Screenshots", files, nowLocal, s, out string? skip);

            Assert.Empty(steps);
            Assert.Contains("Screenshots", skip);
        }

        [Fact]
        public void CapturePlan_LargeFileAgeZero_KeepsEveryCapture()
        {
            var nowLocal = Now.ToLocalTime();
            var files = new Dictionary<string, long> { [CaptureName(nowLocal.AddDays(-300))] = 100 };

            Assert.Empty(HousekeepingCapturePlan.For(@"C:\pics\AgentEyes", files, nowLocal,
                new HousekeepingSettings { KeepVideoDays = 0 }, out _));
        }

        // ---- end to end over fabricated recordings (AC4 - AC7, AC9, AC10) -----------------------

        private string Fabricate(string root, string name, int ageDays, bool keep = false, bool audio = false)
        {
            string dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir);
            void Write(string rel, int bytes)
            {
                string p = Path.Combine(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, new byte[bytes]);
            }

            Write("transcript.txt", 300);
            Write("transcript.json", 400);
            Write("thumb.jpg", 500);
            if (audio)
            {
                Write("audio.wav", 50_000);
                ManifestStore.Replace(dir, new Manifest
                {
                    Mode = "audio", Label = name, CreatedUtc = Now.AddDays(-ageDays).ToString("o"),
                    Transcript = "transcript.txt", Title = "An audio note", AudioFile = "audio.wav", Keep = keep,
                });
                return dir;
            }

            Write("recording.mp4", 90_000);
            Write("recording.original.mp4", 80_000);
            Write("system.original.wv", 70_000);
            Write("raw.mp4.ffmpeg.log", 2_000);
            Write("shots/frame_001.png", 10_000);
            Write("shots/region_200x100.png", 1_000);
            File.WriteAllText(Path.Combine(dir, "walkthrough.html"), "<html><img src=\"shots/frame_001.png\"/></html>");
            ManifestStore.Replace(dir, new Manifest
            {
                Mode = "video", Label = name, CreatedUtc = Now.AddDays(-ageDays).ToString("o"),
                Transcript = "transcript.txt", Title = "A video", VideoFile = "recording.mp4", Keep = keep,
                Walkthrough = "walkthrough.html",
                Files = new List<string> { "recording.mp4", "recording.original.mp4", "system.original.wv" },
                OriginalFiles = new List<string> { "recording.original.mp4", "system.original.wv" },
            });
            return dir;
        }

        private static HashSet<string> FilesIn(string dir) =>
            Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(dir, p).Replace('\\', '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        [Fact]
        public void Run_Defaults_AppliesBothTiersAndSparesKeep()
        {
            string root = Path.Combine(_temp, "Videos-AgentEyes");
            Directory.CreateDirectory(root);
            string d6 = Fabricate(root, "r06", 6);
            string d8 = Fabricate(root, "r08", 8);
            string a8 = Fabricate(root, "a08", 8, audio: true);
            string d364 = Fabricate(root, "r364", 364);
            string d366 = Fabricate(root, "r366", 366);
            string k400 = Fabricate(root, "k400", 400, keep: true);
            var before6 = FilesIn(d6);
            var beforeKeep = FilesIn(k400);

            var report = Housekeeper.Run(root, new HousekeepingSettings(), "test", () => false, Now);

            // AC5: six days old - untouched.
            Assert.Equal(before6, FilesIn(d6));

            // AC4: eight days old - large files gone, the text stays.
            var after8 = FilesIn(d8);
            foreach (string gone in new[] { "recording.mp4", "recording.original.mp4", "system.original.wv", "raw.mp4.ffmpeg.log", "shots/frame_001.png" })
                Assert.DoesNotContain(gone, after8);
            foreach (string kept in new[] { "transcript.txt", "transcript.json", "thumb.jpg", "manifest.json", "walkthrough.html", "shots/region_200x100.png" })
                Assert.Contains(kept, after8);
            var m8 = Manifest.Load(d8);
            Assert.Null(m8.VideoFile);
            Assert.Equal("A video", m8.Title);
            Assert.Equal("transcript.txt", m8.Transcript);
            Assert.Empty(m8.OriginalFiles);

            // An eight-day-old AUDIO recording loses its audio and keeps its text.
            Assert.DoesNotContain("audio.wav", FilesIn(a8));
            Assert.Contains("transcript.txt", FilesIn(a8));
            Assert.Null(Manifest.Load(a8).AudioFile);

            // AC6: 364 days keeps its text; 366 days is gone entirely.
            Assert.Contains("transcript.txt", FilesIn(d364));
            Assert.DoesNotContain("recording.mp4", FilesIn(d364));
            Assert.False(Directory.Exists(d366));

            // AC7: Keep at 400 days - untouched by both tiers.
            Assert.Equal(beforeKeep, FilesIn(k400));

            Assert.False(report.ReportOnly);
            Assert.True(report.BytesReclaimed > 0);
            Assert.Contains(report.Recordings, r => r.Recording == "r366"
                && r.Steps.Single().Kind == nameof(HousekeepingKind.DeleteRecording) && r.Steps.Single().Outcome == "done");
            Assert.Contains(report.Recordings, r => r.Recording == "k400" && r.Skipped != null);
        }

        [Fact]
        public void Run_ReportOnly_ListsTheDeletionsAndChangesNothing()
        {
            string root = Path.Combine(_temp, "Videos-AgentEyes");
            Directory.CreateDirectory(root);
            Fabricate(root, "r08", 8);
            Fabricate(root, "r366", 366);
            string pics = Path.Combine(_temp, "Pictures-AgentEyes");
            Directory.CreateDirectory(pics);
            File.WriteAllBytes(Path.Combine(pics, CaptureName(Now.ToLocalTime().AddDays(-8))), new byte[64]);
            var before = FilesIn(_temp);

            var report = Housekeeper.Run(root, new HousekeepingSettings { ReportOnly = true, CaptureFolders = new[] { pics } },
                "test", () => false, Now);

            Assert.Equal(before, FilesIn(_temp));
            Assert.True(report.ReportOnly);
            Assert.True(report.BytesPlanned > 0);
            Assert.All(report.Recordings.SelectMany(r => r.Steps), s => Assert.Equal("planned", s.Outcome));
            Assert.Contains(report.Captures, c => c.Steps.Any(s => s.Kind == nameof(HousekeepingKind.DeleteCapture) && s.Outcome == "planned"));
        }

        [Fact]
        public void Run_Captures_DeletesOnlyOldAgentEyesFilesInTheDedicatedFolder()
        {
            string root = Path.Combine(_temp, "Videos-AgentEyes");
            Directory.CreateDirectory(root);
            string pics = Path.Combine(_temp, "Pictures", "AgentEyes");
            string shots = Path.Combine(_temp, "Pictures", "Screenshots");
            Directory.CreateDirectory(pics);
            Directory.CreateDirectory(shots);
            var nowLocal = Now.ToLocalTime();
            string old = CaptureName(nowLocal.AddDays(-8));
            string fresh = CaptureName(nowLocal.AddDays(-6).AddMinutes(1));
            File.WriteAllBytes(Path.Combine(pics, old), new byte[1000]);
            File.WriteAllBytes(Path.Combine(pics, fresh), new byte[1000]);
            File.WriteAllBytes(Path.Combine(pics, "holiday.png"), new byte[1000]);
            Directory.CreateDirectory(Path.Combine(pics, "sub"));
            File.WriteAllBytes(Path.Combine(pics, "sub", old), new byte[1000]);
            File.WriteAllBytes(Path.Combine(shots, old), new byte[1000]);
            File.WriteAllBytes(Path.Combine(shots, "Screenshot 2025-01-01 120000.png"), new byte[1000]);

            var settings = new HousekeepingSettings
            {
                // The Screenshots folder is listed as a capture folder on purpose: a custom capture
                // folder pointed at it must still be refused.
                CaptureFolders = new[] { pics, shots },
                ProtectedCaptureFolders = new[] { shots },
            };

            var report = Housekeeper.Run(root, settings, "test", () => false, Now);

            Assert.False(File.Exists(Path.Combine(pics, old)));
            Assert.True(File.Exists(Path.Combine(pics, fresh)));
            Assert.True(File.Exists(Path.Combine(pics, "holiday.png")));
            Assert.True(File.Exists(Path.Combine(pics, "sub", old)));
            Assert.True(File.Exists(Path.Combine(shots, old)));
            Assert.True(File.Exists(Path.Combine(shots, "Screenshot 2025-01-01 120000.png")));
            Assert.Equal(1000, report.BytesReclaimed);
            Assert.Contains(report.Captures, c => c.Recording == shots && c.Skipped != null);
        }

        // ---- the config upgrade (AC11) ---------------------------------------------------------

        [Fact]
        public void FromJson_OldUntouchedDefaults_UpgradesToSevenDaysAndRealDeletion()
        {
            var c = AgentEyes.App.Config.FromJson(@"{ ""HousekeepingEnabled"": true, ""HousekeepingReportOnly"": true, ""HousekeepingKeepVideoDays"": 30, ""HousekeepingPreservedOriginalDays"": 30 }");

            Assert.Equal(7, c.HousekeepingKeepVideoDays);
            Assert.False(c.HousekeepingReportOnly);
            Assert.Equal(365, c.HousekeepingDeleteRecordingDays);
            Assert.Equal(AgentEyes.App.Config.CurrentHousekeepingDefaults, c.HousekeepingDefaultsVersion);
            Assert.True(c.HousekeepingUpgradedOnLoad);
        }

        [Fact]
        public void FromJson_ThirtyDaysWithRealDeletionAlreadyOn_StillMovesToSeven()
        {
            // The owner's real config.json (Delivery Lead, 2026-11-28): report-only already off, the old
            // preserved-original setting at 7, the large-file age still at the shipped default 30. 30 was
            // a default, not a choice, so it moves to 7 whatever ReportOnly holds.
            var c = AgentEyes.App.Config.FromJson(@"{ ""HousekeepingReportOnly"": false, ""HousekeepingPreservedOriginalDays"": 7, ""HousekeepingKeepVideoDays"": 30 }");

            Assert.Equal(7, c.HousekeepingKeepVideoDays);
            Assert.False(c.HousekeepingReportOnly);
            Assert.Equal(365, c.HousekeepingDeleteRecordingDays);
            Assert.True(c.HousekeepingUpgradedOnLoad);
            Assert.Equal(7, c.HousekeepingSettings().PreservedOriginalDays);
        }

        [Fact]
        public void FromJson_ExplicitFortyFiveDays_KeepsFortyFive()
        {
            var c = AgentEyes.App.Config.FromJson(@"{ ""HousekeepingReportOnly"": true, ""HousekeepingKeepVideoDays"": 45 }");

            Assert.Equal(45, c.HousekeepingKeepVideoDays);
        }

        [Fact]
        public void FromJson_AlreadyUpgraded_ThirtyChosenByTheUser_StaysThirty()
        {
            var c = AgentEyes.App.Config.FromJson(@"{ ""HousekeepingKeepVideoDays"": 30, ""HousekeepingReportOnly"": true, ""HousekeepingDefaultsVersion"": 1 }");

            Assert.Equal(30, c.HousekeepingKeepVideoDays);
            Assert.True(c.HousekeepingReportOnly);
            Assert.False(c.HousekeepingUpgradedOnLoad);
        }

        [Fact]
        public void MigrateHousekeepingDefaults_RunsOnce()
        {
            var c = new AgentEyes.App.Config { HousekeepingKeepVideoDays = 30, HousekeepingReportOnly = true };

            Assert.True(c.MigrateHousekeepingDefaults());
            c.HousekeepingKeepVideoDays = 30; // the user then chooses 30 deliberately
            Assert.False(c.MigrateHousekeepingDefaults());
            Assert.Equal(30, c.HousekeepingKeepVideoDays);
        }

        [Fact]
        public void FromJson_UpgradedConfig_RoundTripsTheStamp()
        {
            var c = AgentEyes.App.Config.FromJson(@"{ ""HousekeepingKeepVideoDays"": 30, ""HousekeepingReportOnly"": true }");
            string written = System.Text.Json.JsonSerializer.Serialize(c);

            var again = AgentEyes.App.Config.FromJson(written);

            Assert.Equal(7, again.HousekeepingKeepVideoDays);
            Assert.False(again.HousekeepingUpgradedOnLoad);
            Assert.DoesNotContain("HousekeepingUpgradedOnLoad", written);
        }

        // ---- the Storage tab's report text ---------------------------------------------------

        [Fact]
        public void FormatReport_ListsEveryPlannedDeletion()
        {
            var report = new HousekeepingReport
            {
                ReportOnly = true,
                RecordingsExamined = 1,
                Recordings =
                {
                    new HousekeepingRecordingReport
                    {
                        Recording = "r08", AgeDays = 8,
                        Steps = { new HousekeepingStepReport { Kind = "ExpireRecording", File = "recording.mp4", Bytes = 1_048_576, BytesReclaimed = 1_048_576, Outcome = "planned" } },
                    },
                },
                Captures =
                {
                    new HousekeepingRecordingReport
                    {
                        Recording = @"C:\pics\AgentEyes",
                        Steps = { new HousekeepingStepReport { Kind = "DeleteCapture", File = "AgentEyes_x.png", Bytes = 10, Outcome = "planned" } },
                    },
                },
            };

            string text = AgentEyes.App.SettingsDialog.FormatReport(report);

            Assert.StartsWith("PREVIEW - nothing was changed.", text);
            Assert.Contains("r08 (8 d): ExpireRecording recording.mp4 1.0 MB [planned]", text);
            Assert.Contains("DeleteCapture AgentEyes_x.png", text);
        }
    }
}
