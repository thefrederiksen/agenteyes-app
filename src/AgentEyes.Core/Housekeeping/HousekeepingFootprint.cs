using System;
using System.IO;
using System.Linq;

namespace AgentEyes.Housekeeping
{
    /// <summary>What the recordings root occupies, split the way the Storage tab talks about it.</summary>
    internal sealed class HousekeepingFootprintResult
    {
        public int Recordings { get; init; }

        /// <summary>Video, audio, originals, frames, logs - the files the large-file age removes.</summary>
        public long LargeBytes { get; init; }

        /// <summary>Transcripts, titles, summaries, manifests, walkthrough pages, thumbnails.</summary>
        public long TextBytes { get; init; }
    }

    /// <summary>
    /// Measures the recordings root for the Storage tab's "current disk use" line (issue #235).
    ///
    /// Read-only and approximate on purpose: it classifies by file name to give the reader a sense of
    /// where the space is. It is NEVER used to decide what to delete - that is
    /// <see cref="HousekeepingPlan"/>'s job alone, by positive identification.
    /// </summary>
    internal static class HousekeepingFootprint
    {
        private static readonly string[] TextExtensions =
            { ".txt", ".json", ".vtt", ".srt", ".html", ".htm", ".md", ".lock", ".tmp" };

        /// <summary>True for a file the large-file age keeps (text, or the thumbnail).</summary>
        public static bool IsTextFile(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            string name = Path.GetFileName(fileName);
            if (name.StartsWith("thumb.", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.EndsWith(HousekeepingPlan.LogSuffix, StringComparison.OrdinalIgnoreCase)) return false;
            string ext = Path.GetExtension(name);
            return TextExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Walk the root once. A root that does not exist yet is a fresh install with no recordings -
        /// the folder is created by the first recording - so it measures as zero recordings, which is
        /// the true answer, and the log says why.
        /// </summary>
        public static HousekeepingFootprintResult Measure(string root)
        {
            Log.Info($"[HousekeepingFootprint] Measure: root={root}");
            if (!Directory.Exists(root))
            {
                Log.Info("[HousekeepingFootprint] Measure: the recordings folder does not exist yet; 0 recordings");
                return new HousekeepingFootprintResult();
            }

            int recordings = 0;
            long large = 0, text = 0;
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                if (!File.Exists(Path.Combine(dir, ManifestStore.FileName))) continue;
                recordings++;
                foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    long size;
                    try { size = new FileInfo(file).Length; }
                    catch (IOException) { continue; }
                    if (IsTextFile(file)) text += size; else large += size;
                }
            }

            Log.Info($"[HousekeepingFootprint] Measure: {recordings} recording(s), large={large:N0} text={text:N0}");
            return new HousekeepingFootprintResult { Recordings = recordings, LargeBytes = large, TextBytes = text };
        }
    }
}
