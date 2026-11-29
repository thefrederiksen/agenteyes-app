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
            HousekeepingPlan.For(m, disk, age, settings ?? new HousekeepingSettings(), true, out _);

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
        public void Plan_CeilingAdvancedAge_NeverDeletesTheWholeRecording()
        {
            // QA note on PR #236: the footprint ceiling advances a recording's age to the large-file age.
            // With equal ages (which validation allows) that advanced age reached the whole-recording
            // tier and would delete a young recording's transcript. The delete keys on the real age.
            var s = new HousekeepingSettings { KeepVideoDays = 7, PreservedOriginalDays = 7, DeleteRecordingDays = 7 };

            var steps = HousekeepingPlan.For(VideoManifest(), VideoDisk(), 7, s, true, out _, trueAgeDays: 2);

            Assert.DoesNotContain(steps, st => st.Kind == HousekeepingKind.DeleteRecording);
            Assert.Contains(steps, st => st.Kind == HousekeepingKind.ExpireRecording);
        }

        [Fact]
        public void Run_CeilingWithEqualAges_KeepsTheTranscriptOfAYoungerRecording()
        {
            // The ceiling never advances anything younger than HousekeepingCeiling.MinProtectedDays (7),
            // so the case is a 10-day-old recording under equal 30 / 30 ages: advanced to 30, it must
            // lose its large files and keep its transcript.
            string root = Path.Combine(_temp, "Videos-AgentEyes");
            Directory.CreateDirectory(root);
            string young = Fabricate(root, "r010", 10);
            var s = new HousekeepingSettings { KeepVideoDays = 30, PreservedOriginalDays = 30, DeleteRecordingDays = 30, CeilingBytes = 1 };

            Housekeeper.Run(root, s, "test", () => false, Now);

            Assert.True(Directory.Exists(young));
            Assert.Contains("transcript.txt", FilesIn(young));
            Assert.DoesNotContain("recording.mp4", FilesIn(young));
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

            var steps = HousekeepingPlan.For(m, VideoDisk(), 400, new HousekeepingSettings(), true, out string? skip);

            Assert.Empty(steps);
            Assert.Contains("deferred mux", skip);
        }

        [Fact]
        public void Plan_WholeRecordingAge_HistoricalCaptureOwner_IsStillDeleted()
        {
            // Review Gate on PR #236: every stopped recording keeps Manifest.CaptureOwner as provenance
            // (RecordingService writes it at start; nothing clears it). It is not liveness, so it must
            // not keep a 366-day recording forever. Liveness is checked by the runner (CaptureLock).
            var m = VideoManifest();
            m.CaptureOwner = new Manifest.CaptureOwnerInfo { Host = "x", Pid = 1, ProcessStartUtc = Now.AddDays(-366) };

            var steps = HousekeepingPlan.For(m, VideoDisk(), 366, new HousekeepingSettings(), true, out _);

            Assert.Equal(HousekeepingKind.DeleteRecording, Assert.Single(steps).Kind);
        }

        // ---- Keep ------------------------------------------------------------------------------

        [Theory]
        [InlineData(8)]
        [InlineData(400)]
        public void Plan_KeepRecording_IsUntouchedByBothTiers(int age)
        {
            var steps = HousekeepingPlan.For(VideoManifest(keep: true), VideoDisk(), age, new HousekeepingSettings(), true, out string? skip);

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

            var steps = HousekeepingCapturePlan.For(@"C:\pics\AgentEyes", NoProtected, files, Now, TimeZoneInfo.Local, new HousekeepingSettings(), out _);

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

            Assert.Empty(HousekeepingCapturePlan.For(@"C:\pics\AgentEyes", NoProtected, files, Now, TimeZoneInfo.Local, new HousekeepingSettings(), out _));
        }

        [Fact]
        public void CapturePlan_TheWindowsScreenshotsFolder_IsRefusedWhateverItHolds()
        {
            var nowLocal = Now.ToLocalTime();
            var files = new Dictionary<string, long> { [CaptureName(nowLocal.AddDays(-30))] = 100 };
            var steps = HousekeepingCapturePlan.For(@"C:\Users\x\Pictures\Screenshots",
                new[] { @"C:\Users\x\Pictures\Screenshots\" }, files, Now, TimeZoneInfo.Local, new HousekeepingSettings(), out string? skip);

            Assert.Empty(steps);
            Assert.Contains("Screenshots", skip);
        }

        [Fact]
        public void CapturePlan_LargeFileAgeZero_KeepsEveryCapture()
        {
            var nowLocal = Now.ToLocalTime();
            var files = new Dictionary<string, long> { [CaptureName(nowLocal.AddDays(-300))] = 100 };

            Assert.Empty(HousekeepingCapturePlan.For(@"C:\pics\AgentEyes", NoProtected, files, Now, TimeZoneInfo.Local,
                new HousekeepingSettings { KeepVideoDays = 0 }, out _));
        }

        private static readonly IReadOnlyList<string> NoProtected = Array.Empty<string>();

        // ---- capture age across daylight saving (Review Gate on PR #236) -----------------------

        private static TimeZoneInfo Eastern() => TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        [Fact]
        public void CapturePlan_SpringForward_SixDaysTwentyThreeHours_IsKept()
        {
            // Named 01:30 on 8 March 2026 (EST, 06:30 UTC). Checked at 01:30 on 15 March (EDT, 05:30
            // UTC): seven local days but six days 23 hours elapsed. Must be kept.
            var zone = Eastern();
            string name = CaptureName(new DateTime(2026, 3, 8, 1, 30, 0));
            var files = new Dictionary<string, long> { [name] = 100 };
            var nowUtc = new DateTime(2026, 3, 15, 5, 30, 0, DateTimeKind.Utc);

            Assert.Empty(HousekeepingCapturePlan.For(@"C:\pics\AgentEyes", NoProtected, files, nowUtc, zone, new HousekeepingSettings(), out _));
            Assert.Single(HousekeepingCapturePlan.For(@"C:\pics\AgentEyes", NoProtected, files, nowUtc.AddHours(1), zone, new HousekeepingSettings(), out _));
        }

        [Fact]
        public void TryCaptureUtc_SkippedSpringHour_IsNotTrusted()
        {
            // 02:30 on 8 March 2026 never happened in Eastern time.
            Assert.False(HousekeepingCapturePlan.TryCaptureUtc(CaptureName(new DateTime(2026, 3, 8, 2, 30, 0)), Eastern(), out _));
        }

        [Fact]
        public void TryCaptureUtc_RepeatedAutumnHour_TakesTheLaterInstant()
        {
            // 01:30 on 1 November 2026 happens twice: 05:30 UTC (EDT) and 06:30 UTC (EST). The later
            // instant makes the capture younger - the direction that keeps.
            Assert.True(HousekeepingCapturePlan.TryCaptureUtc(CaptureName(new DateTime(2026, 11, 1, 1, 30, 0)), Eastern(), out var utc));
            Assert.Equal(new DateTime(2026, 11, 1, 6, 30, 0, DateTimeKind.Utc), utc);
        }

        // ---- the screenshots taken during a recording (Review Gate on PR #236) -----------------

        [Theory]
        [InlineData("shots/00m12s.png", true)]
        [InlineData("shots/01m05s.png", true)]
        [InlineData("shots/125m00s.png", true)]
        [InlineData("shots/region_200x100.png", false)]
        [InlineData("shots/monitor1_full.png", false)]
        [InlineData("shots/frame_001.png", false)]
        [InlineData("shots/holiday.png", false)]
        [InlineData("shots/00m12s.jpg", false)]
        [InlineData("00m12s.png", false)]
        [InlineData("shots/sub/00m12s.png", false)]
        public void IsMarkerScreenshotFile_OnlyTheTimecodeName(string path, bool expected)
        {
            Assert.Equal(expected, HousekeepingPlan.IsMarkerScreenshotFile(path));
        }

        private static Manifest WithMarkers(Manifest m, params string[] files)
        {
            foreach (string f in files) m.Shots.Add(new Manifest.ShotEntry { File = f, OffsetSeconds = 12 });
            return m;
        }

        [Fact]
        public void Plan_PastTheLargeFileAge_PlansTheMarkerScreenshotsNamedInShots()
        {
            var disk = VideoDisk();
            disk["shots/00m12s.png"] = 70_000;
            disk["shots/01m30s.png"] = 900_000;
            disk["shots/02m00s.png"] = 4_000;      // marker-shaped but NOT in Shots: not positively ours
            disk["shots/holiday.png"] = 5_000;
            var m = WithMarkers(VideoManifest(), "shots/00m12s.png", "shots/01m30s.png", "shots/holiday.png");

            var step = Assert.Single(Plan(m, disk, 8), s => s.Kind == HousekeepingKind.DeleteScreenshots);
            Assert.Equal(970_000, step.Bytes);
            Assert.Empty(Plan(m, disk, 6).Where(s => s.Kind == HousekeepingKind.DeleteScreenshots));
        }

        [Fact]
        public void Plan_ShotModeFolder_IsNeverTouchedByTheLargeFileAge()
        {
            // A one-shot screenshot folder: the PNG IS the recording. Only the whole-recording age removes it.
            var m = new Manifest { Mode = "shot", CreatedUtc = Now.ToString("o"), Files = new List<string> { "region_200x100.png" } };
            var disk = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { ["manifest.json"] = 500, ["region_200x100.png"] = 80_000 };

            Assert.Empty(HousekeepingPlan.For(m, disk, 30, new HousekeepingSettings(), true, out _));
            Assert.Equal(HousekeepingKind.DeleteRecording, Assert.Single(HousekeepingPlan.For(m, disk, 366, new HousekeepingSettings(), true, out _)).Kind);
        }

        // ---- imports age from when they entered the library (Review Gate on PR #236) ------------

        [Fact]
        public void AgeBasis_ImportWithImportedUtc_IsTheImportTime()
        {
            var m = new Manifest { Imported = true, CreatedUtc = Now.AddDays(-730).ToString("o"), ImportedUtc = Now.AddDays(-1).ToString("o") };

            var basis = Housekeeper.AgeBasisUtc(_temp, m, out _);

            Assert.Equal(Now.AddDays(-1), basis!.Value, TimeSpan.FromSeconds(1));
        }

        [Fact]
        public void Run_OldSourceImportedToday_IsNotTouched()
        {
            string root = Path.Combine(_temp, "Videos-AgentEyes");
            string dir = Fabricate(root, "import", 730);
            ManifestStore.Update(dir, m => m.Imported = true);   // a pre-#235 import: no ImportedUtc
            var before = FilesIn(dir);

            var report = Housekeeper.Run(root, new HousekeepingSettings(), "test", () => false, DateTime.UtcNow);

            // Its manifest.json was created just now, so the import is 0 days old whatever the source date.
            Assert.Equal(before, FilesIn(dir));
            Assert.Empty(report.Recordings.SelectMany(r => r.Steps));
        }

        // ---- the whole delete is all or nothing (Review Gate on PR #236) ------------------------

        [Fact]
        public void Run_DeleteRecording_FileInUse_RemovesNothing()
        {
            string dir = FabricateOld(out string root);
            var before = FilesIn(dir);
            using (new FileStream(Path.Combine(dir, "recording.mp4"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var report = Housekeeper.Run(root, new HousekeepingSettings(), "test", () => false, Now);

                Assert.Contains(report.Recordings.Single().Steps, s => s.Outcome == "refused" && s.Error!.Contains("in use"));
            }
            Assert.Equal(before, FilesIn(dir));
        }

        [Fact]
        public void Run_InterruptedDelete_IsFinishedAndNothingElseMatches()
        {
            string root = Path.Combine(_temp, "Videos-AgentEyes");
            string leftover = Path.Combine(root, "r400" + Housekeeper.DeletingSuffix);
            string lookalike = Path.Combine(root, "r400.deleting");
            Directory.CreateDirectory(leftover);
            Directory.CreateDirectory(lookalike);
            File.WriteAllBytes(Path.Combine(leftover, "recording.mp4"), new byte[10]);

            Housekeeper.Run(root, new HousekeepingSettings(), "test", () => false, Now);

            Assert.False(Directory.Exists(leftover));
            Assert.True(Directory.Exists(lookalike));
        }

        // ---- the whole-recording delete re-validates at execution (Review Gate on PR #236) ------

        private string FabricateOld(out string root)
        {
            root = Path.Combine(_temp, "Videos-AgentEyes");
            Directory.CreateDirectory(root);
            return Fabricate(root, "r400", 400);
        }

        private HousekeepingReport RunWithSeam(string root, Action<string> seam) =>
            Housekeeper.Run(root, new HousekeepingSettings(), "test", () => false, Now, beforeDeleteRecordingValidates: seam);

        [Fact]
        public void Run_DeleteRecording_MarkedKeepAfterPlanning_IsRefused()
        {
            string dir = FabricateOld(out string root);

            var report = RunWithSeam(root, d => ManifestStore.Update(d, m => m.Keep = true));

            Assert.True(Directory.Exists(dir));
            Assert.Contains(report.Recordings.Single().Steps, s => s.Outcome == "refused" && s.Error!.Contains("Keep"));
        }

        [Fact]
        public void Run_DeleteRecording_MuxPendingAfterPlanning_IsRefused()
        {
            string dir = FabricateOld(out string root);

            var report = RunWithSeam(root, d => ManifestStore.Update(d, m => m.PendingMux = new Manifest.PendingMuxInfo { Mode = "video", Source = "mic" }));

            Assert.True(Directory.Exists(dir));
            Assert.Contains(report.Recordings.Single().Steps, s => s.Outcome == "refused" && s.Error!.Contains("mux"));
        }

        [Fact]
        public void Run_DeleteRecording_CaptureStartedAfterPlanning_IsRefused()
        {
            string dir = FabricateOld(out string root);
            CaptureLock? held = null;
            try
            {
                var report = RunWithSeam(root, d => held = CaptureLock.TryAcquire(d, "test capture", out _));

                Assert.NotNull(held);
                Assert.True(Directory.Exists(dir));
                Assert.Contains(report.Recordings.Single().Steps, s => s.Outcome == "refused");
            }
            finally
            {
                held?.Dispose();
            }
        }

        [Fact]
        public void Run_DeleteRecording_WorkClaimedAfterPlanning_IsRefused()
        {
            string dir = FabricateOld(out string root);
            RecordingClaimTicket ticket = default;
            try
            {
                var report = RunWithSeam(root, d => RecordingWorkset.TryClaim(d, RecordingWorkKind.Stage, "test stage", out ticket));

                Assert.True(Directory.Exists(dir));
                Assert.Contains(report.Recordings.Single().Steps, s => s.Outcome == "refused" && s.Error!.Contains("owns"));
            }
            finally
            {
                RecordingWorkset.Release(ticket);
            }
        }

        /// <summary>
        /// Issue #250: the seam belongs to the pass it was handed to. It used to be a process-wide
        /// static, so while one of the tests above held it, a whole-recording delete in ANOTHER test
        /// class running in parallel (HousekeepingTranscriptGuardTests) went through it, was marked
        /// Keep, and was refused - an intermittent red on Windows CI (run 46203293885).
        ///
        /// This forces that interleaving instead of hoping for it: pass A is parked INSIDE its seam
        /// (so the seam is unambiguously "set") while the very test that flaked runs to completion on
        /// this thread. The seam marks Keep on any directory it is given, exactly like the offending
        /// seams; if it fires for the other pass, that pass's recording survives and the guard test
        /// fails. The waits are deadlock guards only - every step is ordered by an event.
        /// </summary>
        [Fact]
        public void Run_DeleteRecording_SeamOnOnePass_IsNotInvokedByAConcurrentPass()
        {
            string dirA = FabricateOld(out string rootA);
            var foreign = new List<string>();
            using var parked = new System.Threading.ManualResetEventSlim(false);
            using var release = new System.Threading.ManualResetEventSlim(false);

            void Seam(string d)
            {
                ManifestStore.Update(d, m => m.Keep = true);
                if (!string.Equals(d, dirA, StringComparison.OrdinalIgnoreCase))
                {
                    lock (foreign) foreign.Add(d);
                    return;
                }
                parked.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(60)), "pass A was never released");
            }

            var passA = System.Threading.Tasks.Task.Factory.StartNew(
                () => Housekeeper.Run(rootA, new HousekeepingSettings(), "test", () => false, Now, beforeDeleteRecordingValidates: Seam),
                System.Threading.Tasks.TaskCreationOptions.LongRunning);

            Exception? guardFailure = null;
            try
            {
                Assert.True(parked.Wait(TimeSpan.FromSeconds(60)), "pass A never reached its seam");

                // Pass B: the test that flaked, unchanged, while pass A's seam is live.
                using var guard = new HousekeepingTranscriptGuardTests();
                try { guard.Run_AudioNoTranscript_366Days_DeletedWhole(); }
                catch (Exception ex) { guardFailure = ex; }
            }
            finally
            {
                release.Set();
            }

            var reportA = passA.GetAwaiter().GetResult();

            Assert.Null(guardFailure);
            Assert.Empty(foreign);
            // The seam DID run in its own pass: it marked A's recording Keep, and A refused it.
            Assert.True(Directory.Exists(dirA));
            Assert.Contains(reportA.Recordings.Single().Steps, s => s.Outcome == "refused" && s.Error!.Contains("Keep"));
        }

        [Fact]
        public void Run_DeleteRecording_StoppedRecordingWithProvenanceOnly_IsDeleted()
        {
            string dir = FabricateOld(out string root);
            ManifestStore.Update(dir, m => m.CaptureOwner = new Manifest.CaptureOwnerInfo { Host = Environment.MachineName, Pid = 4242, ProcessStartUtc = Now.AddDays(-400) });

            var report = Housekeeper.Run(root, new HousekeepingSettings(), "test", () => false, Now);

            Assert.False(Directory.Exists(dir));
            Assert.Equal("done", report.Recordings.Single().Steps.Single().Outcome);
        }

        // ---- a missing recordings root still cleans captures (Review Gate on PR #236) -----------

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Run_NoRecordingsRoot_StillHandlesCaptures(bool reportOnly)
        {
            string root = Path.Combine(_temp, "Videos-never-created");
            string pics = Path.Combine(_temp, "Pictures-AgentEyes");
            Directory.CreateDirectory(pics);
            string old = Path.Combine(pics, CaptureName(Now.ToLocalTime().AddDays(-8)));
            File.WriteAllBytes(old, new byte[100]);

            var report = Housekeeper.Run(root, new HousekeepingSettings { ReportOnly = reportOnly, CaptureFolders = new[] { pics } }, "test", () => false, Now);

            Assert.Null(report.NotRun);
            Assert.Single(report.Captures.Single().Steps);
            Assert.Equal(reportOnly, File.Exists(old));
        }

        // ---- the Screenshots folder through a junction (Review Gate on PR #236) -----------------

        [Fact]
        public void Run_CaptureFolderIsAJunctionToTheProtectedFolder_IsRefused()
        {
            string root = Path.Combine(_temp, "Videos-AgentEyes");
            string shots = Path.Combine(_temp, "Screenshots");
            string alias = Path.Combine(_temp, "alias-to-screenshots");
            Directory.CreateDirectory(shots);
            string old = Path.Combine(shots, CaptureName(Now.ToLocalTime().AddDays(-30)));
            File.WriteAllBytes(old, new byte[100]);
            var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{alias}\" \"{shots}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            mk.WaitForExit();
            Assert.True(Directory.Exists(Path.Combine(alias)), "the junction was not created");

            try
            {
                var report = Housekeeper.Run(root, new HousekeepingSettings
                {
                    CaptureFolders = new[] { alias },
                    ProtectedCaptureFolders = new[] { shots },
                }, "test", () => false, Now);

                Assert.True(File.Exists(old));
                Assert.Contains(report.Captures, c => c.Skipped != null && c.Steps.Count == 0);
            }
            finally
            {
                Directory.Delete(alias); // removes the junction, never its target's contents
            }
        }

        [Fact]
        public void FolderIdentity_JunctionAndTarget_AreTheSameFolder()
        {
            string target = Path.Combine(_temp, "real");
            string alias = Path.Combine(_temp, "alias");
            Directory.CreateDirectory(target);
            var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{alias}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            mk.WaitForExit();
            try
            {
                string? a = FolderIdentity.Resolve(alias, out _);
                string? t = FolderIdentity.Resolve(target, out _);
                Assert.NotNull(a);
                Assert.True(HousekeepingCapturePlan.SameFolder(a!, t!), $"{a} vs {t}");
            }
            finally
            {
                Directory.Delete(alias);
            }
        }

        // ---- an unreadable config never arms deletion (Review Gate on PR #236) ------------------

        [Fact]
        public void LoadFrom_UnreadableExistingConfig_TurnsCleanupOffAndKeepsTheFile()
        {
            string path = Path.Combine(_temp, "config.json");
            File.WriteAllText(path, "{ \"HousekeepingEnabled\": false, \"HousekeepingKeepVideoDays\": 0, ");

            var c = AgentEyes.App.Config.LoadFrom(path);

            Assert.False(c.HousekeepingEnabled);
            Assert.False(c.HousekeepingSettings().Enabled);
            Assert.NotNull(c.LoadError);
            Assert.Single(Directory.GetFiles(_temp, "config.json.unreadable-*"));
        }

        [Fact]
        public void LoadFrom_LockedConfig_IsLeftByteIdenticalAndSavesAreBlocked()
        {
            string path = Path.Combine(_temp, "config.json");
            File.WriteAllText(path, "{ \"HousekeepingEnabled\": false }");
            byte[] before = File.ReadAllBytes(path);
            AgentEyes.App.Config c;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                c = AgentEyes.App.Config.LoadFrom(path);
            }

            Assert.False(c.HousekeepingEnabled);
            Assert.True(c.SavesBlocked);
            Assert.NotNull(c.LoadError);
            Assert.Empty(Directory.GetFiles(_temp, "config.json.unreadable-*"));
            Assert.Equal(before, File.ReadAllBytes(path));
        }

        [Fact]
        public void FromJson_WholeAgeBelowLargeFileAge_TurnsCleanupOff()
        {
            var c = AgentEyes.App.Config.FromJson("{ \"HousekeepingDefaultsVersion\": 1, \"HousekeepingKeepVideoDays\": 30, \"HousekeepingDeleteRecordingDays\": 10 }");

            Assert.False(c.HousekeepingEnabled);
            Assert.Contains("not valid", c.LoadError);
        }

        [Fact]
        public void FromJson_LegacyPreservedOriginalDays_IsDroppedWithANote()
        {
            var c = AgentEyes.App.Config.FromJson("{ \"HousekeepingReportOnly\": false, \"HousekeepingPreservedOriginalDays\": 90, \"HousekeepingKeepVideoDays\": 45 }");

            Assert.Null(c.HousekeepingPreservedOriginalDays);
            Assert.Equal(45, c.HousekeepingKeepVideoDays);
            Assert.Contains("preserved-original days 90 dropped", c.HousekeepingUpgradeNote);
            Assert.DoesNotContain("HousekeepingPreservedOriginalDays", System.Text.Json.JsonSerializer.Serialize(c));
        }

        [Fact]
        public void LoadFrom_NoFile_IsTheFreshDefaults()
        {
            var c = AgentEyes.App.Config.LoadFrom(Path.Combine(_temp, "absent.json"));

            Assert.True(c.HousekeepingEnabled);
            Assert.Null(c.LoadError);
            Assert.Equal(AgentEyes.App.Config.CurrentHousekeepingDefaults, c.HousekeepingDefaultsVersion);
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
            // The shape Package.WriteTranscript writes; a usable transcript needs a segment with text (#243).
            File.WriteAllText(Path.Combine(dir, "transcript.json"), "[{\"StartSeconds\":0,\"EndSeconds\":2.5,\"Text\":\"hello from the recording\"}]");
            Write("thumb.jpg", 500);
            if (audio)
            {
                Write("audio.wav", 50_000);
                ManifestStore.Replace(dir, new Manifest
                {
                    Mode = "audio", Label = name, CreatedUtc = Now.AddDays(-ageDays).ToString("o"),
                    Transcript = "transcript.json", Title = "An audio note", AudioFile = "audio.wav", Keep = keep,
                });
                return dir;
            }

            Write("recording.mp4", 90_000);
            Write("recording.original.mp4", 80_000);
            Write("system.original.wv", 70_000);
            Write("raw.mp4.ffmpeg.log", 2_000);
            Write("shots/frame_001.png", 10_000);
            Write("shots/00m12s.png", 1_000);
            Write("shots/holiday.png", 1_000);
            File.WriteAllText(Path.Combine(dir, "walkthrough.html"),
                "<html><img src=\"shots/frame_001.png\"/><img src=\"shots/00m12s.png\"/><img src=\"shots/holiday.png\"/></html>");
            ManifestStore.Replace(dir, new Manifest
            {
                Mode = "video", Label = name, CreatedUtc = Now.AddDays(-ageDays).ToString("o"),
                Transcript = "transcript.json", Title = "A video", VideoFile = "recording.mp4", Keep = keep,
                Walkthrough = "walkthrough.html",
                Shots = new List<Manifest.ShotEntry> { new() { File = "shots/00m12s.png", OffsetSeconds = 12 } },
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
            foreach (string kept in new[] { "transcript.txt", "transcript.json", "thumb.jpg", "manifest.json", "walkthrough.html" })
                Assert.Contains(kept, after8);
            // Review Gate on PR #236: the marker screenshot taken during the recording goes at the
            // large-file age, the page and manifest stop naming it, and an unknown image stays.
            Assert.DoesNotContain("shots/00m12s.png", after8);
            Assert.Contains("shots/holiday.png", after8);
            string page8 = File.ReadAllText(Path.Combine(d8, "walkthrough.html"));
            Assert.DoesNotContain("shots/00m12s.png", page8);
            Assert.Contains("shots/holiday.png", page8);
            Assert.DoesNotContain(Manifest.Load(d8).Shots, x => x.File == "shots/00m12s.png");
            var m8 = Manifest.Load(d8);
            Assert.Null(m8.VideoFile);
            Assert.Equal("A video", m8.Title);
            Assert.Equal("transcript.json", m8.Transcript);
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
