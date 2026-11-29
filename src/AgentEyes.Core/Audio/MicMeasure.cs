using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AgentEyes.Video;

namespace AgentEyes.Audio
{
    /// <summary>
    /// Measures the levels of an already-captured microphone track with one ffmpeg <c>astats</c>
    /// pass, so <see cref="GateCalibration"/> can choose a gate threshold from the real signal
    /// instead of a constant.
    ///
    /// This is affordable precisely because the mic chain runs AFTER the capture, over a file that
    /// is already complete on disk (raw.mp4 or the mic WAV). It is one extra decode with no output.
    /// </summary>
    internal static class MicMeasure
    {
        /// <summary>Marker that ends astats' per-channel sections and begins the summary.</summary>
        private const string OverallMarker = "Overall";

        private const string NoiseFloorKey = "Noise floor dB:";
        private const string RmsKey = "RMS level dB:";

        /// <summary>
        /// The overall noise floor and RMS of the first audio stream in <paramref name="mediaPath"/>.
        ///
        /// Throws ONLY when astats did not report the figures at all - a measurement that did not
        /// happen. It does NOT throw for a figure of -inf: that is ffmpeg's valid report of digital
        /// silence, and it is carried through so <see cref="GateCalibration"/> can resolve it to a
        /// no-gate decision. Conflating the two failed the whole recording (Review Gate round 1,
        /// defect 1): 100 ms of zero samples on the mic made a mixed capture unfinalizable, because
        /// the mux threw, the pending mux was never cleared, and all three retries failed identically
        /// against the same unchanged file.
        /// </summary>
        public static MicLevels Measure(string mediaPath)
        {
            if (string.IsNullOrWhiteSpace(mediaPath))
                throw new ArgumentException("a path is required", nameof(mediaPath));

            Log.Info($"[MicMeasure] Measure: path={mediaPath}");

            string stderr = RunAstats(mediaPath, null);
            var levels = ParseOverall(stderr);

            if (levels == null)
            {
                string tail = stderr.Length <= 600 ? stderr : "..." + stderr.Substring(stderr.Length - 600);
                string msg = $"could not measure the microphone levels of {mediaPath}: ffmpeg astats "
                           + $"did not report both '{NoiseFloorKey}' and '{RmsKey}' in its {OverallMarker} "
                           + $"section. The gate threshold is derived from this measurement and there "
                           + $"is no default to fall back on. ffmpeg said: {tail}";
                Log.Error($"[MicMeasure] Measure FAILED: {msg}");
                throw new UsageException(msg);
            }

            // A -inf FLOOR beside a FINITE RMS means the take CONTAINS digital silence, not that it
            // IS silent - a slow-starting or briefly muted microphone emits a few hundred
            // milliseconds of zeros and then records normally. Round 1 threw on that and stranded
            // the recording; round 2 caught the over-correction, where treating the minimum as the
            // whole answer disabled a genuinely useful gate for the rest of a noisy take.
            //
            // The zeros are not noise, so they are removed and the floor is measured again on the
            // signal that is actually there. The RMS is kept from the FULL take: it is the level
            // proxy for the whole recording, and trimming would only flatter it.
            if (double.IsNegativeInfinity(levels.Value.NoiseFloorDb) && !double.IsInfinity(levels.Value.RmsDb))
            {
                var trimmed = ParseOverall(RunAstats(mediaPath, ZeroTrimFilter));
                if (trimmed != null && !double.IsInfinity(trimmed.Value.NoiseFloorDb))
                {
                    levels = new MicLevels(trimmed.Value.NoiseFloorDb, levels.Value.RmsDb);
                    Log.Info($"[MicMeasure] Measure: the take contains digital silence; floor "
                             + $"re-measured without it -> {levels.Value}");
                }
                else
                {
                    Log.Info("[MicMeasure] Measure: the take is silent throughout - no floor to measure");
                }
            }

            Log.Info($"[MicMeasure] Measure: {levels.Value}");
            return levels.Value;
        }

        /// <summary>
        /// Drops stretches of digital silence, leading ones included, so a floor can be measured on
        /// the signal rather than on the gaps. -100 dB is far below any real microphone noise and
        /// well above nothing at all, so it catches zeros without eating quiet room tone.
        /// </summary>
        private const string ZeroTrimFilter =
            "silenceremove=start_periods=1:start_threshold=-100dB:start_duration=0"
            + ":stop_periods=-1:stop_threshold=-100dB:stop_duration=0.01,";

        /// <summary>
        /// Pulls the two figures out of astats' text output, reading only the summary section so a
        /// per-channel figure can never be mistaken for the overall one. Null when either is absent.
        /// </summary>
        internal static MicLevels? ParseOverall(string astatsOutput)
        {
            if (string.IsNullOrEmpty(astatsOutput)) return null;

            int overall = astatsOutput.LastIndexOf(OverallMarker, StringComparison.Ordinal);
            if (overall < 0) return null;

            string summary = astatsOutput.Substring(overall);
            double? floor = ValueAfter(summary, NoiseFloorKey);
            double? rms = ValueAfter(summary, RmsKey);

            return floor == null || rms == null ? null : new MicLevels(floor.Value, rms.Value);
        }

        /// <summary>The first finite number following <paramref name="key"/>, or null.</summary>
        private static double? ValueAfter(string text, string key)
        {
            int at = text.IndexOf(key, StringComparison.Ordinal);
            if (at < 0) return null;

            int start = at + key.Length;
            int end = start;
            while (end < text.Length && text[end] != '\n' && text[end] != '\r') end++;

            string raw = text.Substring(start, end - start).Trim();

            // ffmpeg spells these itself and .NET's parser does not recognise them. INFINITIES ARE
            // VALUES, NOT FAILURES: astats writes "-inf" for a track containing digital silence, and
            // that is a true statement about the audio - the quietest part really is zero. Erasing it
            // to "no measurement" here is what made a 100 ms run of zero samples fail a whole mixed
            // recording (Review Gate round 1, defect 1). It is carried out so the calibration can
            // decide what it means.
            if (raw.Equals("-inf", StringComparison.OrdinalIgnoreCase)) return double.NegativeInfinity;
            if (raw.Equals("inf", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("+inf", StringComparison.OrdinalIgnoreCase)) return double.PositiveInfinity;
            if (raw.Equals("nan", StringComparison.OrdinalIgnoreCase)) return double.NaN;

            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                ? value
                : (double?)null;
        }

        private static string RunAstats(string mediaPath, string? prefilter)
        {
            var psi = new ProcessStartInfo
            {
                FileName = FfmpegLocator.Ffmpeg(),
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[]
            {
                "-hide_banner", "-nostats",
                "-i", mediaPath,
                "-map", "0:a",
                "-af", (prefilter ?? "") + "astats=metadata=1:reset=0",
                "-f", "null", "-",
            })
            {
                psi.ArgumentList.Add(a);
            }

            using var p = Process.Start(psi)!;
            // Issue #189: stderr on a dedicated thread, never BeginErrorReadLine (see ChildPipeReader).
            var err = new StringBuilder();
            var stderr = ChildPipeReader.Start(p.StandardError, line => err.AppendLine(line), "ffmpeg astats stderr");
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            stderr.Join();
            return err.ToString();
        }
    }
}
