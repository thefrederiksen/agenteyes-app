using System;
using System.IO;
using AgentEyes.Housekeeping;
using Xunit;

namespace AgentEyes.Tests.Mac
{
    /// <summary>
    /// Issue #244 on the two symbolic links EVERY Mac has: /tmp -&gt; private/tmp and
    /// /var -&gt; private/var. $TMPDIR lives under /var, so the ordinary macOS temp folder is reached
    /// through a symlinked ancestor without anybody creating a link - which is why the defect was
    /// invisible to a run based under /private/tmp and live under the default $TMPDIR.
    ///
    /// The platform-neutral cases, including the protected-folder check itself, are in
    /// Shared/FolderIdentitySymlinkTests.cs, compiled into this suite and the Linux one.
    /// </summary>
    public sealed class MacFolderIdentityTests : IDisposable
    {
        private readonly string _temp;

        public MacFolderIdentityTests()
        {
            // Path.GetTempPath() is $TMPDIR on a Mac: /var/folders/<...>/T/, under the /var symlink.
            _temp = Path.Combine(Path.GetTempPath(), "agenteyes-244-mac", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temp);
        }

        public void Dispose()
        {
            if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
        }

        [MacOnlyFact]
        public void Resolve_TheSameFolderUnderVarAndUnderPrivateVar_HasOneIdentity()
        {
            Assert.StartsWith("/var/", _temp);  // the premise: $TMPDIR really is under the /var symlink
            string underPrivateVar = "/private" + _temp;
            Assert.True(Directory.Exists(underPrivateVar), $"{underPrivateVar} is not the same folder");

            string? viaVar = FolderIdentity.Resolve(_temp, out string? varWhy);
            string? viaPrivateVar = FolderIdentity.Resolve(underPrivateVar, out string? privateWhy);

            Assert.Null(varWhy);
            Assert.Null(privateWhy);
            Assert.Equal(underPrivateVar, viaVar);
            Assert.Equal(underPrivateVar, viaPrivateVar);
            Assert.True(HousekeepingCapturePlan.SameFolder(viaVar!, viaPrivateVar!), $"{viaVar} vs {viaPrivateVar}");
        }

        [MacOnlyFact]
        public void Resolve_ALinkWhoseTargetIsSpeltThroughTheVarSymlink_HasTheFoldersIdentity()
        {
            // The verifier's case, exactly (PR #242, evidence/06b): a folder in $TMPDIR and a symbolic
            // link to it whose target string therefore begins /var/folders/... . One substitution of
            // that link leaves the /var in the answer; the folder itself resolves to /private/var,
            // and the protected-folder check compared the two and found them different.
            string folder = Path.Combine(_temp, "SharedShots");
            string link = Path.Combine(_temp, "LinkToSharedShots");
            Directory.CreateDirectory(folder);
            Directory.CreateSymbolicLink(link, folder);
            Assert.StartsWith("/var/", folder);

            string? viaLink = FolderIdentity.Resolve(link, out string? linkWhy);
            string? direct = FolderIdentity.Resolve(folder, out string? directWhy);

            Assert.Null(linkWhy);
            Assert.Null(directWhy);
            Assert.StartsWith("/private/var/", viaLink);
            Assert.Equal(direct, viaLink);
            Assert.True(HousekeepingCapturePlan.SameFolder(viaLink!, direct!), $"{viaLink} vs {direct}");
        }

        [MacOnlyFact]
        public void Resolve_SlashTmp_IsSlashPrivateTmp()
        {
            Assert.Equal("/private/tmp", FolderIdentity.Resolve("/tmp", out string? why));
            Assert.Null(why);
        }
    }
}
