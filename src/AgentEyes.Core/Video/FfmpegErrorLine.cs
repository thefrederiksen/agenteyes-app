using System;
using System.Text.RegularExpressions;

namespace AgentEyes.Video
{
    /// <summary>
    /// Finds the line in ffmpeg's stderr that says what went wrong, so a failed start can QUOTE
    /// ffmpeg instead of guessing (issue #260). The old message for an immediate exit named the
    /// microphone whenever one was configured, whatever ffmpeg had said; when ffmpeg 9.1 refused an
    /// option, every user was told their microphone "may not match any DirectShow input device"
    /// while the log said, in plain words, that the command line was wrong.
    ///
    /// The FIRST matching line is the one wanted: ffmpeg prints the cause first and then the
    /// consequences ("Error opening input file ...", "Error opening input files: Invalid argument"),
    /// which say only that something failed.
    /// </summary>
    internal static class FfmpegErrorLine
    {
        /// <summary>Longest quote put into a message; a longer line is cut and marked.</summary>
        internal const int MaxLength = 300;

        // Words ffmpeg uses when it reports a failure. Matched case-insensitively.
        private static readonly Regex ErrorWords = new(
            @"error|invalid|cannot|could not|not found|unrecognized|fail|no such|unable|denied|"
            + @"not supported|does not|refused|extends outside",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // "[in#0 @ 000002457b9b1600] " -> "[in#0] ": the address changes every run and means
        // nothing to a reader; the context name in front of it says which input failed.
        private static readonly Regex ContextAddress = new(
            @"^\[([^\]@]+?) @ (0x)?[0-9a-fA-F]+\]", RegexOptions.CultureInvariant);

        /// <summary>
        /// The first line of <paramref name="stderr"/> that reports a failure, trimmed, with the
        /// per-run address taken out of its context tag and cut to <see cref="MaxLength"/>; or null
        /// when ffmpeg printed no such line. Progress lines ("frame=", "size=") and indented lines
        /// (the stream and metadata listing) are never chosen.
        /// </summary>
        internal static string? First(string? stderr)
        {
            if (string.IsNullOrEmpty(stderr)) return null;
            foreach (string raw in stderr.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0 || char.IsWhiteSpace(line[0])) continue;
                if (line.StartsWith("frame=", StringComparison.Ordinal)
                    || line.StartsWith("size=", StringComparison.Ordinal)) continue;
                if (!ErrorWords.IsMatch(line)) continue;

                line = ContextAddress.Replace(line.Trim(), "[$1]");
                if (line.Length > MaxLength) line = line.Substring(0, MaxLength) + " ...";
                return line;
            }
            return null;
        }

        /// <summary>
        /// "ffmpeg said: "&lt;first error line&gt;"" for a user-facing message, or a plain statement
        /// that it printed no error line - never an invented cause.
        /// </summary>
        internal static string Quote(string? stderr)
        {
            string? line = First(stderr);
            return line == null
                ? "ffmpeg printed no error line."
                : $"ffmpeg said: \"{line}\"";
        }
    }
}
