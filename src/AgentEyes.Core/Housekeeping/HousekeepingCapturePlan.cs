using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentEyes.Housekeeping
{
    /// <summary>
    /// The decision layer for AgentEyes' own Capture-tab screenshots (issue #235): given ONE capture
    /// folder's top-level files, say which of them have reached the large-file age.
    ///
    /// Pure, for the same reason <see cref="HousekeepingPlan"/> is: a destructive sweep must be
    /// provable without being run. It deletes by POSITIVE identification only. A file is planned when
    /// its whole name is AgentEyes' own capture pattern, <c>AgentEyes_yyyy-MM-dd_HHmmss_WxH.png</c>
    /// (<see cref="CaptureService.FileNameFor"/>), its timestamp parses as a real date, and that date
    /// is old enough. Any other file - another tool's screenshot, a renamed capture, a subfolder - has
    /// no code path that can reach it. A folder on the protected list (the Windows Screenshots known
    /// folder, which other tools share) is refused outright, whatever it contains.
    /// </summary>
    internal static class HousekeepingCapturePlan
    {
        // The exact shape CaptureService.FileNameFor writes. Anchored at both ends, case-sensitive on
        // the prefix, and only .png - a pattern is how an allowlist grows to cover something nobody
        // checked, so this one is as narrow as the writer.
        private static readonly Regex CaptureName = new(
            @"^AgentEyes_(?<date>\d{4}-\d{2}-\d{2})_(?<time>\d{6})_\d+x\d+\.png$",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// True when <paramref name="fileName"/> is one of AgentEyes' own capture files, with the LOCAL
        /// time it was taken (the name carries local time, as the capture wrote it).
        /// </summary>
        public static bool TryParseCapture(string fileName, out DateTime takenLocal)
        {
            takenLocal = default;
            if (string.IsNullOrEmpty(fileName)) return false;
            var m = CaptureName.Match(fileName);
            if (!m.Success) return false;
            return DateTime.TryParseExact(
                m.Groups["date"].Value + "_" + m.Groups["time"].Value,
                "yyyy-MM-dd_HHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out takenLocal);
        }

        /// <summary>
        /// The instant a capture was taken, in UTC (Review Gate on PR #236). The name carries LOCAL
        /// wall-clock time, and wall-clock subtraction across a daylight-saving change is off by an
        /// hour - enough to delete a capture before its age has really passed. So the name's time is
        /// placed on the timeline through <paramref name="zone"/>:
        ///   - a time that never happened (the hour skipped in spring) is NOT a capture time this
        ///     code can trust, so it returns false and the file is kept;
        ///   - an ambiguous time (the hour repeated in autumn) takes the LATER of its two instants,
        ///     which makes the file look younger - the direction that keeps.
        /// </summary>
        public static bool TryCaptureUtc(string fileName, TimeZoneInfo zone, out DateTime takenUtc)
        {
            takenUtc = default;
            if (!TryParseCapture(fileName, out DateTime local)) return false;
            var wall = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(wall)) return false;
            if (zone.IsAmbiguousTime(wall))
            {
                // The smaller offset is the later instant (UTC = wall - offset).
                TimeSpan smallest = zone.GetAmbiguousTimeOffsets(wall).Min();
                takenUtc = DateTime.SpecifyKind(wall - smallest, DateTimeKind.Utc);
                return true;
            }
            takenUtc = TimeZoneInfo.ConvertTimeToUtc(wall, zone);
            return true;
        }

        /// <summary>True when two folder paths name the same folder (full path, no trailing separator).</summary>
        public static bool SameFolder(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            string na = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a.Trim()));
            string nb = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b.Trim()));
            var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(na, nb, cmp);
        }

        /// <summary>
        /// Plan one capture folder.
        /// </summary>
        /// <param name="folder">The folder's resolved identity (FolderIdentity), for the protected check.</param>
        /// <param name="protectedFolders">The protected folders' resolved identities.</param>
        /// <param name="topLevelFiles">File NAME (no directory) to size in bytes, top level only.</param>
        /// <param name="nowUtc">The clock.</param>
        /// <param name="zone">The time zone the capture names were written in.</param>
        /// <param name="settings">What the pass is allowed to do.</param>
        /// <param name="skipReason">Set when the whole folder is exempt, for the report.</param>
        public static IReadOnlyList<HousekeepingStep> For(
            string folder,
            IReadOnlyList<string> protectedFolders,
            IReadOnlyDictionary<string, long> topLevelFiles,
            DateTime nowUtc,
            TimeZoneInfo zone,
            HousekeepingSettings settings,
            out string? skipReason)
        {
            var steps = new List<HousekeepingStep>();
            skipReason = null;

            if (!settings.Enabled)
            {
                skipReason = "housekeeping is turned off";
                return steps;
            }

            if (protectedFolders.Any(p => SameFolder(p, folder)))
            {
                skipReason = "this is the Windows Screenshots folder, which other tools share; AgentEyes never cleans it";
                return steps;
            }

            if (settings.KeepVideoDays <= 0)
            {
                skipReason = "the large-file age is 0 (never), so captures are kept";
                return steps;
            }

            foreach (var entry in topLevelFiles.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                if (!TryCaptureUtc(entry.Key, zone, out DateTime takenUtc)) continue;

                int ageDays = (int)Math.Floor((nowUtc - takenUtc).TotalDays);
                if (ageDays < settings.KeepVideoDays) continue;

                steps.Add(new HousekeepingStep
                {
                    Kind = HousekeepingKind.DeleteCapture,
                    File = entry.Key,
                    Bytes = entry.Value,
                    Reason = $"an AgentEyes capture taken {ageDays} days ago; captures go with the large files "
                           + $"after {settings.KeepVideoDays} days",
                });
            }

            return steps;
        }
    }
}
