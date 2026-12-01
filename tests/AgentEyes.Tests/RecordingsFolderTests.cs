using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentEyes;
using AgentEyes.AlwaysOn;
using AgentEyes.App;
using AgentEyes.Housekeeping;
using AgentEyes.Tests.Shared;
using Xunit;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Issue #264: the recordings folder chosen in Settings, and the copy-verify-delete move.
    ///
    /// Every move here runs between THROWAWAY temp folders filled with plain bytes. Nothing touches
    /// the owner's real recordings folder, and no ffmpeg is started.
    /// </summary>
    public class RecordingsFolderTests : IDisposable
    {
        private readonly string _temp;
        private readonly string _from;
        private readonly string _to;

        public RecordingsFolderTests()
        {
            _temp = Path.Combine(Path.GetTempPath(), "agenteyes-recfolder-" + Guid.NewGuid().ToString("N"));
            _from = Path.Combine(_temp, "old", "AgentEyes");
            _to = Path.Combine(_temp, "OneDrive", "AgentEyes");
            Directory.CreateDirectory(_from);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true); }
            catch (IOException) { /* a temp directory that outlives the test is not a test failure */ }
        }

        // ---- fixtures --------------------------------------------------------------------------

        /// <summary>Three recordings, nested folders, distinct sizes. Returns relative path -> size.</summary>
        private Dictionary<string, long> SeedRecordings()
        {
            var files = new Dictionary<string, long>
            {
                [Path.Combine("2026-11-30_101500_video", "recording.mp4")] = 300_000,
                [Path.Combine("2026-11-30_101500_video", "manifest.json")] = 1_200,
                [Path.Combine("2026-11-30_101500_video", "shots", "monitor1_full.png")] = 45_000,
                [Path.Combine("2026-12-01_090000_audio", "audio.wav")] = 220_000,
                [Path.Combine("2026-12-01_090000_audio", "transcript.txt")] = 900,
                [Path.Combine("AlwaysOn", "clip_0001.mp4")] = 150_000,
            };
            var rng = new Random(264);
            foreach (var (rel, size) in files)
            {
                string path = Path.Combine(_from, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var bytes = new byte[size];
                rng.NextBytes(bytes);
                File.WriteAllBytes(path, bytes);
            }
            return files;
        }

        private static (int Files, long Bytes) Listing(string folder) => RecordingsMover.Measure(folder);

        /// <summary>Every seeded file exists in at least one of the two folders with its original size.</summary>
        private void AssertNothingLost(Dictionary<string, long> files)
        {
            foreach (var (rel, size) in files)
            {
                bool inOld = new FileInfo(Path.Combine(_from, rel)) is { Exists: true } a && a.Length == size;
                bool inNew = new FileInfo(Path.Combine(_to, rel)) is { Exists: true } b && b.Length == size;
                Assert.True(inOld || inNew, $"{rel} is in neither folder at its original size");
            }
        }

        // ---- setting resolution ----------------------------------------------------------------

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Resolve_EmptySetting_ReturnsDefault(string? configured)
        {
            string def = Path.Combine(_temp, "Videos", "AgentEyes");
            Assert.Equal(def, RecordingsFolderSetting.Resolve(configured, def));
        }

        [Fact]
        public void Resolve_SetFolder_ReturnsConfiguredWithoutTrailingSeparator()
        {
            string def = Path.Combine(_temp, "Videos", "AgentEyes");
            Assert.Equal(_to, RecordingsFolderSetting.Resolve(_to + Path.DirectorySeparatorChar, def));
        }

        [Fact]
        public void ReadFile_NoFile_ReturnsNullSoTheDefaultApplies()
        {
            Assert.Null(RecordingsFolderSetting.ReadFile(Path.Combine(_temp, "absent.json")));
        }

        [Fact]
        public void WriteFile_ThenReadFile_RoundTripsTheFolder()
        {
            string file = Path.Combine(_temp, "cfg", RecordingsFolderSetting.FileName);
            RecordingsFolderSetting.WriteFile(file, _to);
            Assert.Equal(_to, RecordingsFolderSetting.ReadFile(file));
            Assert.False(File.Exists(file + ".tmp"));
        }

        [Fact]
        public void WriteFile_Null_ReadsBackAsDefault()
        {
            string file = Path.Combine(_temp, RecordingsFolderSetting.FileName);
            RecordingsFolderSetting.WriteFile(file, null);
            Assert.Null(RecordingsFolderSetting.ReadFile(file));
        }

        [Fact]
        public void ReadFile_CorruptFile_ThrowsNamingTheFileInsteadOfUsingTheDefault()
        {
            string file = Path.Combine(_temp, RecordingsFolderSetting.FileName);
            File.WriteAllText(file, "{ not json");
            var ex = Assert.Throws<InvalidOperationException>(() => RecordingsFolderSetting.ReadFile(file));
            Assert.Contains(file, ex.Message);
        }

        // ---- refusals --------------------------------------------------------------------------

        [Fact]
        public void NestingRefusal_TargetInsideCurrentRoot_Refused()
        {
            string? why = RecordingsMover.NestingRefusal(_from, Path.Combine(_from, "sub"));
            Assert.NotNull(why);
            Assert.Contains("inside the current recordings folder", why);
        }

        [Fact]
        public void NestingRefusal_CurrentRootInsideTarget_Refused()
        {
            string? why = RecordingsMover.NestingRefusal(_from, Path.GetDirectoryName(_from)!);
            Assert.NotNull(why);
            Assert.Contains("does not contain the current one", why);
        }

        [Fact]
        public void NestingRefusal_SiblingWithSamePrefix_NotRefused()
        {
            Assert.Null(RecordingsMover.NestingRefusal(_from, _from + "2"));
            Assert.Null(RecordingsMover.NestingRefusal(_from, _to));
        }

        [Fact]
        public void SpaceRefusal_NotEnoughFree_NamesTheGbNeededAndFree()
        {
            long gib = 1024L * 1024 * 1024;
            string? why = RecordingsMover.SpaceRefusal(5 * gib, 2 * gib);
            Assert.NotNull(why);
            Assert.Contains("needs 5.00 GB", why);
            Assert.Contains("2.00 GB is free", why);
        }

        [Fact]
        public void SpaceRefusal_Enough_Null()
        {
            Assert.Null(RecordingsMover.SpaceRefusal(100, 100));
        }

        [Fact]
        public void WritableRefusal_WritableFolder_NullAndLeavesNoProbe()
        {
            Directory.CreateDirectory(_to);
            Assert.Null(RecordingsMover.WritableRefusal(_to));
            Assert.Empty(Directory.EnumerateFileSystemEntries(_to));
        }

        [Fact]
        public void WritableRefusal_FolderNotThereYet_NullAndDoesNotCreateIt()
        {
            string notYet = Path.Combine(_temp, "new", "AgentEyes");
            Assert.Null(RecordingsMover.WritableRefusal(notYet));
            Assert.False(Directory.Exists(notYet), "asking whether a folder is writable must not create it");
        }

        [Fact]
        public void WritableRefusal_PathUnderAFile_Refused()
        {
            // A read-only parent: the probe cannot be written.
            string ro = Path.Combine(_temp, "readonly");
            Directory.CreateDirectory(ro);
            var acl = new DirectoryInfo(ro);
            var sec = System.IO.FileSystemAclExtensions.GetAccessControl(acl);
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            var deny = new System.Security.AccessControl.FileSystemAccessRule(me,
                System.Security.AccessControl.FileSystemRights.WriteData | System.Security.AccessControl.FileSystemRights.CreateFiles,
                System.Security.AccessControl.AccessControlType.Deny);
            sec.AddAccessRule(deny);
            System.IO.FileSystemAclExtensions.SetAccessControl(acl, sec);
            try
            {
                string? why = RecordingsMover.WritableRefusal(ro);
                Assert.NotNull(why);
                Assert.Contains("cannot write", why);
            }
            finally
            {
                sec.RemoveAccessRule(deny);
                System.IO.FileSystemAclExtensions.SetAccessControl(acl, sec);
            }
        }

        [Fact]
        public void BusyReasonFor_EachBusyState_RefusesAndIdleAllows()
        {
            Assert.Null(RecordingsFolderUi.BusyReasonFor("idle", false, false, false));
            Assert.Contains("recording is running", RecordingsFolderUi.BusyReasonFor("recording", false, false, false));
            Assert.Contains("recording is running", RecordingsFolderUi.BusyReasonFor("finalizing", false, false, false));
            Assert.Contains("Always-on", RecordingsFolderUi.BusyReasonFor("idle", true, false, false));
            Assert.Contains("Always-on", RecordingsFolderUi.BusyReasonFor("idle", false, true, false));
            Assert.Contains("processed", RecordingsFolderUi.BusyReasonFor("idle", false, false, true));
        }

        // ---- plan ------------------------------------------------------------------------------

        [Fact]
        public void Plan_SeededRoot_CountsEveryFileAndBytesStillToCopy()
        {
            var files = SeedRecordings();
            var plan = RecordingsMover.Plan(_from, _to);
            Assert.Equal(files.Count, plan.FileCount);
            Assert.Equal(files.Values.Sum(), plan.TotalBytes);
            Assert.Equal(files.Values.Sum(), plan.BytesToCopy);
        }

        // ---- the move --------------------------------------------------------------------------

        [Fact]
        public async Task RunAsync_HappyPath_MovesEveryFileThenSwitchesThenDeletesOld()
        {
            var files = SeedRecordings();
            var before = Listing(_from);
            int commits = 0;
            bool oldStillWholeAtCommit = false;

            var result = await RecordingsMover.RunAsync(_from, _to, () =>
            {
                commits++;
                oldStillWholeAtCommit = Listing(_from) == before;   // nothing deleted before the switch
            });

            Assert.Equal(1, commits);
            Assert.True(oldStillWholeAtCommit);
            Assert.Equal(before, Listing(_to));
            foreach (var (rel, size) in files) Assert.Equal(size, new FileInfo(Path.Combine(_to, rel)).Length);
            Assert.Equal((0, 0L), Listing(_from));
            Assert.True(result.OldRootRemoved);
            Assert.False(Directory.Exists(_from));
            Assert.Equal(files.Count, result.Copied);
            Assert.Equal(files.Count, result.DeletedFromOld);
            Assert.Empty(result.Leftovers);
        }

        [Fact]
        public async Task RunAsync_CancelledPartway_SettingUnchangedNothingLostAndRerunCopiesOnlyTheRest()
        {
            var files = SeedRecordings();
            using var cts = new CancellationTokenSource();
            int copiedFirstRun = 0;
            RecordingsFileCopier cancelAfterTwo = async (s, d, p, ct) =>
            {
                await RecordingsMover.CopyFileAsync(s, d, p, ct);
                if (++copiedFirstRun == 2) cts.Cancel();
            };
            bool committed = false;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                RecordingsMover.RunAsync(_from, _to, () => committed = true, null, cts.Token, cancelAfterTwo));

            Assert.False(committed);
            AssertNothingLost(files);
            Assert.Equal(files.Count, Listing(_from).Files);   // nothing deleted from the old folder
            Assert.Empty(Directory.EnumerateFiles(_to, "*" + RecordingsMover.PartSuffix, SearchOption.AllDirectories));

            int copiedSecondRun = 0;
            RecordingsFileCopier counting = async (s, d, p, ct) =>
            {
                copiedSecondRun++;
                await RecordingsMover.CopyFileAsync(s, d, p, ct);
            };
            var result = await RecordingsMover.RunAsync(_from, _to, () => committed = true, null, default, counting);

            Assert.True(committed);
            Assert.Equal(2, result.AlreadyPresent);
            Assert.Equal(files.Count - 2, copiedSecondRun);
            Assert.Equal(files.Count, Listing(_to).Files);
            Assert.False(Directory.Exists(_from));
        }

        [Fact]
        public async Task RunAsync_ResumeAfterAFailedRun_DoesNotCopyTheVerifiedFilesAgain()
        {
            var files = SeedRecordings();
            string locked = Path.Combine(_from, "AlwaysOn", "clip_0001.mp4");
            // First run: one file cannot be read, so the move fails before the switch - but the other
            // files were copied, verified and journaled.
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
                await Assert.ThrowsAsync<RecordingsMoveException>(() => RecordingsMover.RunAsync(_from, _to, () => { }));
            Assert.Equal(files.Count, Listing(_from).Files);

            var copied = new List<string>();
            RecordingsFileCopier recording = async (s, d, p, ct) =>
            {
                copied.Add(Path.GetRelativePath(_from, s));
                await RecordingsMover.CopyFileAsync(s, d, p, ct);
            };
            var result = await RecordingsMover.RunAsync(_from, _to, () => { }, null, default, recording);

            Assert.Equal(new[] { Path.Combine("AlwaysOn", "clip_0001.mp4") }, copied);
            Assert.Equal(files.Count - 1, result.AlreadyPresent);
            Assert.False(File.Exists(Path.Combine(_to, RecordingsMover.JournalName)), "the journal goes once the move completes");
            Assert.Equal(files.Count, Listing(_to).Files);
        }

        [Fact]
        public async Task RunAsync_SameSizeFileAlreadyInTarget_RefusedAndTheOriginalIsNotDeleted()
        {
            var files = SeedRecordings();
            string rel = Path.Combine("2026-11-30_101500_video", "manifest.json");
            string stranger = Path.Combine(_to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(stranger)!);
            File.WriteAllBytes(stranger, new byte[files[rel]]);   // same size, different content
            var before = Listing(_from);

            var plan = RecordingsMover.Plan(_from, _to);
            Assert.Equal(new[] { rel }, plan.Conflicts);
            Assert.NotNull(RecordingsMover.ConflictRefusal(plan));
            bool committed = false;
            var ex = await Assert.ThrowsAsync<RecordingsMoveException>(() => RecordingsMover.RunAsync(_from, _to, () => committed = true));

            Assert.Contains(rel, ex.Message);
            Assert.False(committed);
            Assert.Equal(before, Listing(_from));
            Assert.All(File.ReadAllBytes(stranger), b => Assert.Equal(0, b));   // the stranger is untouched too
        }

        [Fact]
        public async Task RunAsync_DifferentSizeFileAlreadyInTarget_RefusedAndNotOverwritten()
        {
            SeedRecordings();
            string rel = Path.Combine("AlwaysOn", "clip_0001.mp4");
            string theirs = Path.Combine(_to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
            File.WriteAllText(theirs, "the user's own clip");

            await Assert.ThrowsAsync<RecordingsMoveException>(() => RecordingsMover.RunAsync(_from, _to, () => { }));

            Assert.Equal("the user's own clip", File.ReadAllText(theirs));
        }

        [Fact]
        public async Task RunAsync_TargetIsAJunctionToTheCurrentFolder_RefusedAndNothingDeleted()
        {
            var files = SeedRecordings();
            string link = Path.Combine(_temp, "link-to-old");
            var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{_from}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            mk.WaitForExit(10_000);
            Assert.True(Directory.Exists(link), "the junction could not be made: " + mk.StandardError.ReadToEnd());
            var before = Listing(_from);

            await Assert.ThrowsAsync<RecordingsMoveException>(() => RecordingsMover.RunAsync(_from, link, () => { }));

            Assert.Equal(before, Listing(_from));
            AssertNothingLost(files);
            Directory.Delete(link);   // removes the junction only, never its target
        }

        [Fact]
        public async Task RunAsync_SizeMismatch_FailsNamingTheFileDeletesNothingAndDoesNotSwitch()
        {
            var files = SeedRecordings();
            var before = Listing(_from);
            string victim = Path.Combine("2026-12-01_090000_audio", "audio.wav");
            RecordingsFileCopier shortCopy = async (s, d, p, ct) =>
            {
                await RecordingsMover.CopyFileAsync(s, d, p, ct);
                if (s.EndsWith(victim, StringComparison.OrdinalIgnoreCase))
                    using (var f = new FileStream(d, FileMode.Open)) f.SetLength(f.Length - 10);
            };
            bool committed = false;

            var ex = await Assert.ThrowsAsync<RecordingsMoveException>(() =>
                RecordingsMover.RunAsync(_from, _to, () => committed = true, null, default, shortCopy));

            Assert.False(committed);
            Assert.Contains(victim, ex.Message);
            Assert.Contains("size mismatch", ex.Message);
            Assert.Equal(before, Listing(_from));
            Assert.False(File.Exists(Path.Combine(_to, victim)), "a short copy must not be left looking like a recording");
            AssertNothingLost(files);
            string log = TestRunIsolation.ReadLog();
            Assert.Contains("size mismatch on " + Path.Combine(_from, victim), log);
        }

        [Fact]
        public async Task RunAsync_CommitThrows_NothingDeletedFromOld()
        {
            SeedRecordings();
            var before = Listing(_from);
            await Assert.ThrowsAsync<IOException>(() =>
                RecordingsMover.RunAsync(_from, _to, () => throw new IOException("setting could not be written")));
            Assert.Equal(before, Listing(_from));
        }

        [Fact]
        public async Task RunAsync_FileChangedAfterCopy_KeptInOldFolderAsLeftover()
        {
            var files = SeedRecordings();
            string changed = Path.Combine(_from, "2026-12-01_090000_audio", "transcript.txt");

            var result = await RecordingsMover.RunAsync(_from, _to, () => File.AppendAllText(changed, "late write"));

            Assert.Contains(changed, result.Leftovers);
            Assert.True(File.Exists(changed));
            Assert.False(result.OldRootRemoved);
            Assert.Equal(files.Count - 1, result.DeletedFromOld);
        }

        /// <summary>Reports progress on the mover's own thread, so a test can act at an exact step.</summary>
        private sealed class SyncProgress : IProgress<RecordingsMoveProgress>
        {
            private readonly Action<RecordingsMoveProgress> _on;
            public SyncProgress(Action<RecordingsMoveProgress> on) { _on = on; }
            public void Report(RecordingsMoveProgress value) => _on(value);
        }

        [Fact]
        public async Task RunAsync_PlannedFileWrittenAgainAfterItsDelete_ReportedAsLeftoverNeverSilent()
        {
            // QA round 3 on #264: a writer the move did not exclude (a walkthrough build finishing)
            // rewrote a transcript in the OLD folder after the mover had deleted it. The late-file scan
            // skipped every planned path, so the move reported zero leftovers while the newest copy
            // sat unlisted in the old folder.
            var files = SeedRecordings();
            string? rewritten = null;
            var progress = new SyncProgress(p =>
            {
                if (rewritten != null || p.Phase != "deleting" || p.CurrentFile == null) return;
                string? gone = files.Keys.Select(rel => Path.Combine(_from, rel)).FirstOrDefault(f => !File.Exists(f));
                if (gone == null) return;   // nothing deleted yet
                File.WriteAllText(gone, "NEW content written after the move deleted this file");
                rewritten = gone;
            });

            var result = await RecordingsMover.RunAsync(_from, _to, () => { }, progress);

            Assert.NotNull(rewritten);
            Assert.Contains(rewritten, result.Leftovers);
            Assert.Single(result.Leftovers);   // listed once
            Assert.True(File.Exists(rewritten));
            Assert.False(result.OldRootRemoved);
        }

        [Fact]
        public async Task RunAsync_PlannedFileChangedAfterCopy_ListedOnceNotTwice()
        {
            SeedRecordings();
            string changed = Path.Combine(_from, "2026-12-01_090000_audio", "transcript.txt");

            var result = await RecordingsMover.RunAsync(_from, _to, () => File.AppendAllText(changed, "late write"));

            Assert.Equal(1, result.Leftovers.Count(l => l == changed));
        }

        [Fact]
        public async Task RunAsync_TargetInsideSource_RefusedBeforeAnythingIsCopied()
        {
            SeedRecordings();
            string inside = Path.Combine(_from, "nested");
            await Assert.ThrowsAsync<RecordingsMoveException>(() => RecordingsMover.RunAsync(_from, inside, () => { }));
            Assert.False(Directory.Exists(inside));
        }

        // ---- always-on clips (decision 2) -------------------------------------------------------

        [Fact]
        public void ClipsFolderFor_NoCustomFolder_FollowsTheRecordingsFolder()
        {
            Assert.Equal(Path.Combine(_to, "AlwaysOn"), AlwaysOnOptions.ClipsFolderFor(null, _to));
            Assert.Equal(Path.Combine(_to, "AlwaysOn"), AlwaysOnOptions.ClipsFolderFor("  ", _to));
        }

        [Fact]
        public void ClipsFolderFor_CustomFolder_StaysOnTheCustomFolder()
        {
            string custom = Path.Combine(_temp, "my-clips");
            Assert.Equal(custom, AlwaysOnOptions.ClipsFolderFor(custom, _to));
        }
    }

    /// <summary>
    /// Issue #264: the PROCESS-WIDE setting and the move guard. Both are global state every recording
    /// start reads, so these run alone (no other test may start a recording while a move is "running").
    /// Every folder is a temp folder; the setting is restored to the default afterwards.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public class RecordingsFolderGlobalCollection
    {
        public const string Name = "RecordingsFolderGlobal";
    }

    [Collection(RecordingsFolderGlobalCollection.Name)]
    public class RecordingsFolderGlobalTests : IDisposable
    {
        private readonly string _temp;

        public RecordingsFolderGlobalTests()
        {
            _temp = Path.Combine(Path.GetTempPath(), "agenteyes-recfolder-global-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temp);
        }

        public void Dispose()
        {
            RecordingsFolderSetting.Set(null);
            try { if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true); }
            catch (IOException) { /* a temp directory that outlives the test is not a test failure */ }
        }

        [Fact]
        public void Set_ConfiguredFolder_EveryReaderFollowsIt()
        {
            string chosen = Path.Combine(_temp, "OneDrive", "AgentEyes");
            Directory.CreateDirectory(chosen);

            RecordingsFolderSetting.Set(chosen);

            Assert.Equal(chosen, RecordingPaths.Root);
            Assert.Equal(chosen, AppDataPaths.RecordingsRoot);
            Assert.Equal(Path.Combine(chosen, "AlwaysOn"), AlwaysOnOptions.DefaultClipsFolder);
            Assert.True(RecordingsFolderSetting.IsConfigured);
            Assert.Null(RecordingsFolderSetting.MissingConfiguredFolder());

            // The CLI is another process: it reads the file, not this process's cache.
            Assert.Equal(chosen, RecordingsFolderSetting.ReadFile(RecordingsFolderSetting.FilePath));
            RecordingsFolderSetting.ReloadForTests();
            Assert.Equal(chosen, RecordingPaths.Root);
        }

        [Fact]
        public void Set_Null_ReturnsToTheDefault()
        {
            RecordingsFolderSetting.Set(Path.Combine(_temp, "x"));
            RecordingsFolderSetting.Set(null);
            Assert.Equal(RecordingsFolderSetting.DefaultRoot, RecordingPaths.Root);
            Assert.False(RecordingsFolderSetting.IsConfigured);
        }

        [Fact]
        public void MissingConfiguredFolder_RefusesRecordingAndNeverCreatesTheFolder()
        {
            string missing = Path.Combine(_temp, "unmounted", "AgentEyes");
            RecordingsFolderSetting.Set(missing);

            Assert.Equal(missing, RecordingsFolderSetting.MissingConfiguredFolder());
            Assert.Equal(missing, RecordingPaths.Root);   // never the default in its place
            var refusal = RecordingGuard.RefusalReason();
            Assert.NotNull(refusal);
            Assert.Contains(missing, refusal);

            var ex = Assert.Throws<UsageException>(() => RecordingPaths.NewDir("video", "test"));
            Assert.Contains(missing, ex.Message);
            Assert.Throws<InvalidOperationException>(() => RecordingsFolderSetting.PrepareToOpen());
            Assert.False(Directory.Exists(missing), "a missing configured folder must never be created");
            Assert.Contains("does not exist", TestRunIsolation.ReadLog());
        }

        [Fact]
        public void MoveInProgress_RecordingStartIsRefusedWithTheMoveMessage()
        {
            var svc = new RecordingService();
            using (RecordingGuard.BeginMove("a", "b"))
            {
                Assert.True(RecordingGuard.MoveInProgress);
                var ex = Assert.Throws<UsageException>(() =>
                    svc.StartAudio(1, AudioSourceKind.Mic, "any-mic", new AudioMixOptions()));
                Assert.Equal(RecordingGuard.MoveInProgressMessage, ex.Message);
                Assert.True(svc.Status().RecordingsMoveInProgress);
                Assert.Throws<UsageException>(() => RecordingPaths.NewDir("audio", "x"));
            }
            Assert.False(RecordingGuard.MoveInProgress);
            Assert.Null(RecordingGuard.RefusalReason());
            Assert.Equal("idle", svc.CurrentState);
        }

        [Fact]
        public async Task RecordStart_OverTheControlApiDuringAMove_IsRefusedSayingAMoveIsInProgress()
        {
            var svc = new RecordingService();
            using var server = TestPorts.StartOnFreePort(p => { var s = new RestServer(svc, p); s.Start(); return s; });
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using (RecordingGuard.BeginMove("a", "b"))
            {
                var resp = await http.PostAsync(server.Url + "record/start",
                    new System.Net.Http.StringContent("{\"mode\":\"audio\",\"source\":\"mic\",\"mic\":\"any\"}", System.Text.Encoding.UTF8, "application/json"));
                string body = await resp.Content.ReadAsStringAsync();
                Assert.False(resp.IsSuccessStatusCode, body);
                Assert.Contains("move is in progress", body);
            }
            Assert.Equal("idle", svc.CurrentState);
        }

        [Fact]
        public void AlwaysOnStart_DuringAMove_IsRefusedAndTheRefusalIsInTheHistory()
        {
            var history = new AlwaysOnHistory(Path.Combine(_temp, "history.jsonl"));
            using var engine = new AlwaysOnEngine(() => throw new InvalidOperationException("no recorder in this test"), () => DateTime.UtcNow, ownTimer: false, history);
            using (RecordingGuard.BeginMove("a", "b"))
            {
                var ex = Assert.Throws<UsageException>(() => engine.Start(new AlwaysOnOptions { ClipsFolder = Path.Combine(_temp, "clips") }, null, "test"));
                Assert.Equal(RecordingGuard.MoveInProgressMessage, ex.Message);
            }
            var events = history.Events(null, AlwaysOnHistory.ParseFilter(null));
            Assert.Contains(events, e => e.Text.Contains("could not start") && e.Text.Contains("move is in progress"));
        }

        [Fact]
        public void SwitchWithoutMoving_Idle_SwitchesAndTouchesNoFile()
        {
            string old = Path.Combine(_temp, "old");
            Directory.CreateDirectory(Path.Combine(old, "rec1"));
            File.WriteAllText(Path.Combine(old, "rec1", "transcript.txt"), "hello");
            RecordingsFolderSetting.Set(old);
            var before = RecordingsMover.Measure(old);
            string target = Path.Combine(_temp, "new", "AgentEyes");
            var saved = RecordingsFolderUi.BusyReason;
            RecordingsFolderUi.BusyReason = () => null;
            try
            {
                Assert.Null(RecordingsFolderUi.SwitchWithoutMoving(old, target));
            }
            finally { RecordingsFolderUi.BusyReason = saved; }

            Assert.Equal(target, RecordingPaths.Root);
            Assert.True(Directory.Exists(target));
            Assert.Equal(before, RecordingsMover.Measure(old));
            Assert.False(RecordingGuard.MoveInProgress);
        }

        [Fact]
        public void SwitchWithoutMoving_Busy_RefusedAndSettingUnchanged()
        {
            string old = Path.Combine(_temp, "old");
            Directory.CreateDirectory(old);
            RecordingsFolderSetting.Set(old);
            var saved = RecordingsFolderUi.BusyReason;
            RecordingsFolderUi.BusyReason = () => RecordingsFolderUi.BusyReasonFor("recording", false, false, false);
            try
            {
                Assert.NotNull(RecordingsFolderUi.SwitchWithoutMoving(old, Path.Combine(_temp, "elsewhere")));
            }
            finally { RecordingsFolderUi.BusyReason = saved; }
            Assert.Equal(old, RecordingPaths.Root);
        }

        [Fact]
        public void Status_ReportsTheRecordingsFolderInEffect()
        {
            string chosen = Path.Combine(_temp, "chosen");
            Directory.CreateDirectory(chosen);
            RecordingsFolderSetting.Set(chosen);
            var status = new RecordingService().Status();
            Assert.Equal(chosen, status.RecordingsFolder);
            Assert.Null(status.RecordingsFolderError);
            Assert.False(status.RecordingsMoveInProgress);
        }

        // ---- review gate on PR #265, defect 1: a move excludes every pass that writes the folder ---------

        /// <summary>A temp recordings root, so a repair pass in these tests scans nothing of the owner's.</summary>
        private string UseTempRoot()
        {
            string root = Path.Combine(_temp, "root", "AgentEyes");
            Directory.CreateDirectory(root);
            RecordingsFolderSetting.Set(root);
            return root;
        }

        [Fact]
        public async Task RepairPass_WhileAMoveHoldsTheRoot_IsSkippedAndHousekeepingNeverRuns()
        {
            UseTempRoot();
            int housekeepingRuns = 0;
            RepairService.HousekeepStep = (root, settings, shouldYield) => { housekeepingRuns++; return new HousekeepingReport(); };
            try
            {
                var repair = new RepairService(() => false) { HousekeepingSettings = () => new HousekeepingSettings { ReportOnly = false } };
                using (RecordingGuard.BeginMove("a", "b"))
                {
                    await repair.RunAsync("timer");
                    var report = await repair.RunHousekeepingNowAsync("api");

                    Assert.Equal(0, housekeepingRuns);
                    Assert.Equal(RecordingGuard.MoveHoldsRootMessage, report.NotRun);
                }

                // Control: the same pass with no move runs housekeeping - so the zero above is the move's doing.
                await repair.RunAsync("timer");
                Assert.Equal(1, housekeepingRuns);
            }
            finally { RepairService.RestoreDefaultSteps(); }
        }

        [Fact]
        public async Task BeginMove_WhileARepairOrHousekeepingPassRuns_IsRefusedNamingThePass()
        {
            UseTempRoot();
            var refusals = new List<string?>();
            // The check runs INSIDE the pass, at the moment housekeeping would delete - the exact moment
            // the gate's failure needed a move to be able to start.
            RepairService.HousekeepStep = (root, settings, shouldYield) =>
            {
                refusals.Add(RecordingGuard.TryBeginMove("a", "b", out var move));
                move?.Dispose();
                return new HousekeepingReport();
            };
            try
            {
                var repair = new RepairService(() => false);
                await repair.RunAsync("timer");
                await repair.RunHousekeepingNowAsync("api");
            }
            finally { RepairService.RestoreDefaultSteps(); }

            Assert.Equal(2, refusals.Count);
            Assert.Contains("repair pass (timer)", refusals[0]);
            Assert.Contains("housekeeping (api)", refusals[1]);
            Assert.False(RecordingGuard.MoveInProgress);

            // Once the passes let go, the move is granted.
            Assert.Null(RecordingGuard.TryBeginMove("a", "b", out var granted));
            Assert.True(RecordingGuard.MoveInProgress);
            granted!.Dispose();
            Assert.Empty(RecordingGuard.RootWork);
        }

        [Fact]
        public void WorkHeldDuringAMove_PostRecordingResumeBurnAndTranslate_AllRefusedAndNothingClaimed()
        {
            string root = UseTempRoot();
            string dir = Path.Combine(root, "2026-11-01_120000_video");
            Directory.CreateDirectory(dir);
            int inFlight = PostRecording.WorkInFlight;

            using (RecordingGuard.BeginMove("a", "b"))
            {
                PostRecording.Run(dir);
                var resumed = PostRecording.Resume(dir, hostedWorkAllowed: false);

                Assert.True(resumed.Skipped);
                Assert.False(RecordingWorkset.IsClaimed(dir));
                Assert.Equal(inFlight, PostRecording.WorkInFlight);
                Assert.Equal(0, PostRecordingQueue.Drain());
                Assert.Equal(RecordingGuard.MoveHoldsRootMessage,
                    Assert.Throws<UsageException>(() => SubtitleBurner.Run(dir, "en")).Message);
                Assert.Equal(RecordingGuard.MoveHoldsRootMessage,
                    Assert.Throws<UsageException>(() => Translator.Run(dir, "de")).Message);
                Assert.False(RecordingGuard.TryEnterRootWork("anything", out var hold));
                Assert.Null(hold);
            }
            Assert.Contains("left unfinished on disk for the repair pass that runs when the move ends", TestRunIsolation.ReadLog());
            Assert.True(RecordingGuard.TryEnterRootWork("anything", out var after));
            after!.Dispose();
        }

        [Fact]
        public void AlwaysOn_HoldsTheRootWhileOn_SoAMoveCannotBeginUntilItIsOff()
        {
            UseTempRoot();
            var history = new AlwaysOnHistory(Path.Combine(_temp, "history.jsonl"));
            using var engine = new AlwaysOnEngine(() => throw new InvalidOperationException("no recorder in this test"), () => DateTime.UtcNow, ownTimer: false, history);
            var options = new AlwaysOnOptions { WorkFolder = Path.Combine(_temp, "ao-work"), ClipsFolder = Path.Combine(_temp, "clips") };

            engine.Start(options, "paused for the test", "test");   // on, paused: no recorder is started
            Assert.True(engine.IsOn);
            Assert.Contains("always-on", RecordingGuard.TryBeginMove("a", "b", out var refused));
            Assert.Null(refused);

            engine.Stop("test");
            Assert.Null(RecordingGuard.TryBeginMove("a", "b", out var granted));
            granted!.Dispose();
        }

        [Fact]
        public void MoveEnded_IsRaisedWhenTheMoveEnds()
        {
            int ended = 0;
            Action onEnded = () => ended++;
            RecordingGuard.MoveEnded += onEnded;
            try
            {
                using (RecordingGuard.BeginMove("a", "b")) Assert.Equal(0, ended);
                Assert.Equal(1, ended);
            }
            finally { RecordingGuard.MoveEnded -= onEnded; }
        }

        // ---- QA round 3 on #264: a walkthrough build and a video import hold the root ---------------

        [Fact]
        public void WalkthroughBuild_DuringAMove_IsRefusedWithTheMoveMessageAndNeverBuilds()
        {
            string root = UseTempRoot();
            string dir = Path.Combine(root, "2026-11-01_120000_video");
            Directory.CreateDirectory(dir);
            int builds = 0;
            Package.BuildStep = (path, interval, scene, frames) => { builds++; return 0; };
            try
            {
                using (RecordingGuard.BeginMove("a", "b"))
                {
                    var ex = Assert.Throws<UsageException>(() => Package.Run(dir, 5.0, null));
                    Assert.Equal(RecordingGuard.MoveHoldsRootMessage, ex.Message);
                    Assert.Equal(0, builds);
                }

                // Control: with no move the same call builds - so the refusal above is the move's doing.
                Assert.Equal(0, Package.Run(dir, 5.0, null));
                Assert.Equal(1, builds);
            }
            finally { Package.RestoreDefaultSteps(); }
            Assert.Empty(RecordingGuard.RootWork);
        }

        [Fact]
        public void BeginMove_WhileAWalkthroughBuildRuns_IsRefusedNamingTheBuild()
        {
            string root = UseTempRoot();
            string dir = Path.Combine(root, "2026-11-01_120000_video");
            Directory.CreateDirectory(dir);
            string? refusal = null;
            // The check runs INSIDE the build, where Package.Run transcribes and writes transcript.*,
            // walkthrough.html and shots/ into the recording's folder.
            Package.BuildStep = (path, interval, scene, frames) =>
            {
                refusal = RecordingGuard.TryBeginMove("a", "b", out var move);
                move?.Dispose();
                return 0;
            };
            try { Package.Run(dir, 5.0, null); }
            finally { Package.RestoreDefaultSteps(); }

            Assert.NotNull(refusal);
            Assert.Contains("walkthrough build (2026-11-01_120000_video)", refusal);
            Assert.False(RecordingGuard.MoveInProgress);
            Assert.Empty(RecordingGuard.RootWork);
        }

        [Fact]
        public async Task VideoImport_DuringAMove_IsRefusedWithTheMoveMessageAndNeverImports()
        {
            UseTempRoot();
            string source = Path.Combine(_temp, "meeting.mp4");
            File.WriteAllBytes(source, new byte[16]);
            int imports = 0;
            VideoImport.ImportStep = path => { imports++; return Task.FromResult(new VideoImport.ImportResult("x", path)); };
            try
            {
                using (RecordingGuard.BeginMove("a", "b"))
                {
                    var ex = await Assert.ThrowsAsync<UsageException>(() => VideoImport.RunAsync(source));
                    Assert.Equal(RecordingGuard.MoveHoldsRootMessage, ex.Message);
                    // The synchronous entry point the Library button, REST /import and the CLI call.
                    Assert.Equal(RecordingGuard.MoveHoldsRootMessage,
                        Assert.Throws<UsageException>(() => VideoImport.Run(source)).Message);
                    Assert.Equal(0, imports);
                }

                // Control: with no move the same call imports - so the refusal above is the move's doing.
                await VideoImport.RunAsync(source);
                Assert.Equal(1, imports);
            }
            finally { VideoImport.RestoreDefaultSteps(); }
            Assert.Empty(RecordingGuard.RootWork);
        }

        [Fact]
        public async Task BeginMove_WhileAVideoImportRuns_IsRefusedNamingTheImport()
        {
            UseTempRoot();
            string source = Path.Combine(_temp, "meeting.mp4");
            File.WriteAllBytes(source, new byte[16]);
            string? refusal = null;
            // The check runs INSIDE the import, where it copies the video in, extracts audio,
            // transcribes and writes the manifest under the recordings root.
            VideoImport.ImportStep = async path =>
            {
                await Task.Yield();   // the import is asynchronous; the hold must survive the await
                refusal = RecordingGuard.TryBeginMove("a", "b", out var move);
                move?.Dispose();
                return new VideoImport.ImportResult("x", path);
            };
            try { await VideoImport.RunAsync(source); }
            finally { VideoImport.RestoreDefaultSteps(); }

            Assert.NotNull(refusal);
            Assert.Contains("video import (meeting.mp4)", refusal);
            Assert.False(RecordingGuard.MoveInProgress);
            Assert.Empty(RecordingGuard.RootWork);
        }

        [Fact]
        public void Screenshot_DuringAMove_IsRefusedByTheRootHoldAndCreatesNoFolder()
        {
            // NewDir only CHECKS the guard; the folder, PNG and manifest are written after it. The
            // one-shot screenshot (REST /screenshot) holds the root across all of it, so during a move
            // it is refused by the hold itself (MoveHoldsRootMessage), before a monitor is touched.
            string root = UseTempRoot();
            using (RecordingGuard.BeginMove("a", "b"))
            {
                var ex = Assert.Throws<UsageException>(() => new RecordingService().Screenshot(0, null));
                Assert.Equal(RecordingGuard.MoveHoldsRootMessage, ex.Message);
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
            Assert.Empty(RecordingGuard.RootWork);
        }

        // ---- review gate on PR #265, defect 2: no path creates a missing configured folder -----------

        [Fact]
        public void OpenClipsFolder_ConfiguredRecordingsFolderMissing_RefusesAndCreatesNothing()
        {
            string missing = Path.Combine(_temp, "unmounted", "AgentEyes");
            Directory.CreateDirectory(Path.GetDirectoryName(missing)!);   // the drive is there; the chosen folder is not
            RecordingsFolderSetting.Set(missing);
            using var ao = new AlwaysOnController(new RecordingService(), new Config());

            var ex = Assert.Throws<InvalidOperationException>(() => ao.OpenClipsFolder());

            Assert.Contains("does not exist", ex.Message);
            Assert.False(Directory.Exists(missing), "Open clips folder must never create a missing configured recordings folder");
            Assert.Throws<InvalidOperationException>(() => RecordingsFolderSetting.RequireRoot("test"));
            Assert.False(Directory.Exists(missing));
            Assert.NotNull(RecordingGuard.RefusalReason());   // recording is still refused
        }

        [Fact]
        public void PrepareClipsFolderToOpen_RootPresentOrCustomFolder_CreatesTheClipsFolder()
        {
            string root = UseTempRoot();
            Assert.Equal(Path.Combine(root, "AlwaysOn"), AlwaysOnOptions.PrepareClipsFolderToOpen(null));
            Assert.True(Directory.Exists(Path.Combine(root, "AlwaysOn")));

            string custom = Path.Combine(_temp, "my-clips");
            Assert.Equal(custom, AlwaysOnOptions.PrepareClipsFolderToOpen(custom));
            Assert.True(Directory.Exists(custom));
        }

        [Fact]
        public void ClipsFolder_AlwaysOnControllerWithoutCustomFolder_FollowsTheSwitch()
        {
            string chosen = Path.Combine(_temp, "chosen");
            Directory.CreateDirectory(chosen);
            RecordingsFolderSetting.Set(chosen);
            var cfg = new Config();
            using var ao = new AlwaysOnController(new RecordingService(), cfg);
            Assert.Equal(Path.Combine(chosen, "AlwaysOn"), ao.ClipsFolder);

            cfg.AlwaysOnClipsFolder = Path.Combine(_temp, "custom");
            Assert.Equal(Path.Combine(_temp, "custom"), ao.ClipsFolder);
        }
    }
}
