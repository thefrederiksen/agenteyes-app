using System;
using Xunit;

namespace AgentEyes.Tests.Mac
{
    /// <summary>
    /// A test of a macOS CONVENTION, not of the engine's logic - one that asserts what the operating
    /// system itself lays out (/tmp and /var being symbolic links, $TMPDIR living under /var), and so
    /// can only hold on a Mac. The sibling of AgentEyes.Tests.Linux's LinuxOnlyFactAttribute, and for
    /// the same reason: almost every test in this suite is pure logic and runs anywhere, and the few
    /// that read a real operating-system convention would fail elsewhere for the right reason, which
    /// is noise rather than a defect. They are skipped there instead, with the reason stated in the
    /// run output.
    /// </summary>
    public sealed class MacOnlyFactAttribute : FactAttribute
    {
        public MacOnlyFactAttribute()
        {
            if (!OperatingSystem.IsMacOS())
            {
                Skip = "asserts a macOS operating-system convention; this is not macOS";
            }
        }
    }
}
