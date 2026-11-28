using System;
using System.IO;
using System.Linq;
using Xunit;

// Issue #244. ONE source file, compiled into the macOS and Linux suites (AgentEyes.Tests.Mac,
// AgentEyes.Tests.Linux) through a <Compile Include="..\Shared\..." Link> in each csproj, because the
// defect and the fix are in FolderIdentity's single non-Windows branch and both platforms run it.
// It is deliberately NOT linked into the Windows suite: creating a symbolic link on Windows needs
// either Developer Mode or an elevated process, and Windows resolves its own aliases through
// GetFinalPathNameByHandle, which is a different code path with its own junction test
// (StorageSettingsTests.FolderIdentity_JunctionAndTarget_AreTheSameFolder).
//
// THE DEFECT, so the tests below are readable as a pair:
//   FolderIdentity.Resolve walked the path component by component and substituted each symbolic
//   link's target, but never re-walked that target. Path.GetFullPath does not resolve links, so a
//   link whose TARGET is spelt through another symbolic link kept that link in the answer. The same
//   folder then had two identities, and the capture cleanup's protected-folder check - which
//   compares identities - found them different and cleaned the folder it exists to protect.
//
// EVERY "IS PROTECTED" TEST IS PAIRED WITH A DELETING TEST THROUGH THE SAME HARNESS. A housekeeper
// that deleted nothing at all would pass the protection assertions below; it cannot pass
// Run_TheSameFolderNotOnTheProtectedList_DeletesTheEightDayCapture, which proves the fixture really
// is one the pass would otherwise clean.
namespace AgentEyes.Tests.Shared
{
    using FolderIdentity = global::AgentEyes.Housekeeping.FolderIdentity;
    using Housekeeper = global::AgentEyes.Housekeeping.Housekeeper;
    using HousekeepingCapturePlan = global::AgentEyes.Housekeeping.HousekeepingCapturePlan;
    using HousekeepingSettings = global::AgentEyes.Housekeeping.HousekeepingSettings;

    public sealed class FolderIdentitySymlinkTests : IDisposable
    {
        private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

        private readonly string _temp;

        public FolderIdentitySymlinkTests()
        {
            _temp = Path.Combine(Path.GetTempPath(), "agenteyes-244", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temp);
        }

        public void Dispose()
        {
            // Delete the links first and BY NAME: Directory.Delete on a symbolic link removes the
            // link, never its target, but a recursive delete of the tree must not be given the
            // chance to walk through one.
            foreach (string link in new[] { Path.Combine(_temp, "via"), Path.Combine(_temp, "alias") })
            {
                if (new DirectoryInfo(link).LinkTarget is not null) File.Delete(link);
            }
            if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
        }

        /// <summary>The name AgentEyes' own Capture tab writes: AgentEyes_yyyy-MM-dd_HHmmss_WxH.png.</summary>
        private static string CaptureName(DateTime local) =>
            $"AgentEyes_{local:yyyy-MM-dd}_{local:HHmmss}_1920x1080.png";

        /// <summary>
        /// The fixture every test here shares, and the shape of the defect:
        ///   &lt;temp&gt;/real/Screenshots   the folder itself, holding one 8-day capture
        ///   &lt;temp&gt;/via               a symbolic link to &lt;temp&gt;/real
        ///   &lt;temp&gt;/alias             a symbolic link whose TARGET is &lt;temp&gt;/via/Screenshots
        /// Reaching the folder through "alias" means following a link whose target has a symlinked
        /// ancestor - two levels, which is exactly what one pass of substitution cannot resolve.
        /// </summary>
        private (string Folder, string Alias, string OldCapture) Fixture()
        {
            string folder = Path.Combine(_temp, "real", "Screenshots");
            Directory.CreateDirectory(folder);
            string oldCapture = CaptureName(Now.ToLocalTime().AddDays(-8));
            File.WriteAllBytes(Path.Combine(folder, oldCapture), new byte[1000]);

            Directory.CreateSymbolicLink(Path.Combine(_temp, "via"), Path.Combine(_temp, "real"));
            string alias = Path.Combine(_temp, "alias");
            Directory.CreateSymbolicLink(alias, Path.Combine(_temp, "via", "Screenshots"));
            Assert.True(Directory.Exists(alias), "the fixture's symbolic links were not created");

            return (folder, alias, oldCapture);
        }

        // ---- the identity itself ----------------------------------------------------------------

        [Fact]
        public void Resolve_ALinkWhoseTargetHasASymlinkedAncestor_HasTheSameIdentityAsTheFolder()
        {
            var f = Fixture();

            string? viaAlias = FolderIdentity.Resolve(f.Alias, out string? aliasWhy);
            string? direct = FolderIdentity.Resolve(f.Folder, out string? directWhy);

            Assert.Null(aliasWhy);
            Assert.Null(directWhy);
            Assert.NotNull(viaAlias);
            Assert.NotNull(direct);
            Assert.True(
                HousekeepingCapturePlan.SameFolder(viaAlias!, direct!),
                $"the same folder resolved to two identities: {viaAlias} vs {direct}");
        }

        [Fact]
        public void Resolve_APathUnderASymlinkedAncestor_HasTheSameIdentityAsTheFolder()
        {
            var f = Fixture();

            // <temp>/via/Screenshots - no link at the END of the path, one in the middle.
            string? under = FolderIdentity.Resolve(Path.Combine(_temp, "via", "Screenshots"), out string? why);
            string? direct = FolderIdentity.Resolve(f.Folder, out _);

            Assert.Null(why);
            Assert.NotNull(under);
            Assert.NotNull(direct);
            Assert.True(
                HousekeepingCapturePlan.SameFolder(under!, direct!),
                $"{under} vs {direct}");
        }

        [Fact]
        public void Resolve_AResolvedIdentity_LeadsThroughNoSymbolicLinkItself()
        {
            var f = Fixture();

            string? resolved = FolderIdentity.Resolve(f.Alias, out _);

            Assert.NotNull(resolved);
            // Walk the answer and assert no component of it is still a link. This is the property the
            // fix is really about; the equality tests above are the consequence of it.
            string walked = Path.GetPathRoot(resolved!) ?? "/";
            foreach (string part in resolved!.Substring(walked.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                walked = Path.Combine(walked, part);
                Assert.Null(new DirectoryInfo(walked).LinkTarget);
            }
        }

        [Fact]
        public void Resolve_ATrailingSeparatorAndADotSegment_DoNotChangeTheIdentity()
        {
            var f = Fixture();

            string? plain = FolderIdentity.Resolve(f.Alias, out _);
            string? dressed = FolderIdentity.Resolve(
                Path.Combine(_temp, "via", ".", "Screenshots") + Path.DirectorySeparatorChar, out _);

            Assert.NotNull(plain);
            Assert.NotNull(dressed);
            Assert.True(HousekeepingCapturePlan.SameFolder(plain!, dressed!), $"{plain} vs {dressed}");
        }

        [Fact]
        public void FollowEveryLink_APathThatLeadsThroughItself_ReturnsNullWithAStatedError()
        {
            // Two links that name each other. The operating system refuses to resolve this, which is
            // why Resolve returns before the walk (Directory.Exists is false) - so the ceiling is
            // tested where it lives.
            string a = Path.Combine(_temp, "loopA");
            string b = Path.Combine(_temp, "loopB");
            Directory.CreateSymbolicLink(a, b);
            Directory.CreateSymbolicLink(b, a);
            try
            {
                Assert.False(Directory.Exists(a), "the loop resolved, so this is not a loop");

                string? resolved = FolderIdentity.FollowEveryLink(a, out string? why);

                Assert.Null(resolved);
                Assert.NotNull(why);
                Assert.Contains("64", why!);
                Assert.Contains("leads through itself", why!);
            }
            finally
            {
                File.Delete(a);
                File.Delete(b);
            }
        }

        // ---- AC1 / AC2: the protected folder, reached through the symlink -----------------------

        [Fact]
        public void Run_AProtectedFolderReachedThroughASymlinkedAncestor_KeepsTheEightDayCapture()
        {
            var f = Fixture();

            var report = Housekeeper.Run(
                Path.Combine(_temp, "Videos-AgentEyes"),
                new HousekeepingSettings
                {
                    CaptureFolders = new[] { f.Alias },
                    ProtectedCaptureFolders = new[] { f.Folder },
                },
                "issue-244-test",
                () => false,
                Now);

            Assert.Null(report.NotRun);
            Assert.True(
                File.Exists(Path.Combine(f.Folder, f.OldCapture)),
                "the capture inside the protected folder was deleted through the symlinked path");
            Assert.Equal(0, report.BytesReclaimed);
            Assert.Contains(report.Captures, c => c.Skipped != null && c.Steps.Count == 0);
        }

        [Fact]
        public void Run_AProtectedFolderSpeltThroughTheSymlink_KeepsTheEightDayCapture()
        {
            // The mirror image: the PROTECTED entry is the one with the link in it, and the capture
            // folder is the plain spelling. Identity has to hold in both directions.
            var f = Fixture();

            var report = Housekeeper.Run(
                Path.Combine(_temp, "Videos-AgentEyes"),
                new HousekeepingSettings
                {
                    CaptureFolders = new[] { f.Folder },
                    ProtectedCaptureFolders = new[] { f.Alias },
                },
                "issue-244-test",
                () => false,
                Now);

            Assert.Null(report.NotRun);
            Assert.True(
                File.Exists(Path.Combine(f.Folder, f.OldCapture)),
                "the capture was deleted although the protected entry names the same folder");
            Assert.Equal(0, report.BytesReclaimed);
        }

        [Fact]
        public void Run_TheSameFolderNotOnTheProtectedList_DeletesTheEightDayCapture()
        {
            // The paired deleting test. Without it, a housekeeper that cleaned nothing would pass
            // both tests above while proving nothing about the protected-folder check.
            var f = Fixture();

            var report = Housekeeper.Run(
                Path.Combine(_temp, "Videos-AgentEyes"),
                new HousekeepingSettings { CaptureFolders = new[] { f.Alias } },
                "issue-244-test",
                () => false,
                Now);

            Assert.Null(report.NotRun);
            Assert.False(
                File.Exists(Path.Combine(f.Folder, f.OldCapture)),
                "the fixture is not one the capture pass would clean, so the protection tests prove nothing");
            Assert.Equal(1000, report.BytesReclaimed);
        }
    }
}
