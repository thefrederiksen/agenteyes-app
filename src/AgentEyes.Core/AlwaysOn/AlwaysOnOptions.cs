using System;
using System.IO;
using Drawing = System.Drawing;

namespace AgentEyes.AlwaysOn
{
    /// <summary>
    /// Everything one always-on run needs (issue #66), resolved by the app from the chosen recording
    /// setup and the Always On page. Immutable for the run; a changed setting takes effect on the next
    /// start.
    /// </summary>
    internal sealed class AlwaysOnOptions
    {
        /// <summary>The preset's name, for the status line and the log.</summary>
        public string SetupName { get; init; } = "";

        /// <summary>The screen region recorded, in virtual-desktop device pixels.</summary>
        public Drawing.Rectangle Capture { get; init; }

        /// <summary>The virtual-desktop bounds, to clamp and pad an oversized region.</summary>
        public Drawing.Rectangle? Desktop { get; init; }

        /// <summary>The microphone recorded into the pieces (DirectShow name), or null for none.</summary>
        public string? DshowMic { get; init; }

        /// <summary>The microphone whose LEVEL is measured when its sound counts (a WaveIn name
        /// fragment). Separate from <see cref="DshowMic"/>: the mic can count without being recorded.</summary>
        public string? MicLevelDevice { get; init; }

        /// <summary>True when the system sound is recorded into the pieces.</summary>
        public bool RecordSystem { get; init; }

        public double MicGain { get; init; } = 1.0;
        public double SystemGain { get; init; } = 0.7;

        /// <summary>Which sound decides what is kept.</summary>
        public SoundSource Counts { get; init; } = SoundSource.Mic;

        /// <summary>The fixed line in dBFS, or null for Auto.</summary>
        public double? ThresholdDb { get; init; }

        /// <summary>How much a clip keeps before its first sound (issue #79). See <see cref="AlwaysOnKeepSettings"/>.</summary>
        public TimeSpan KeepBefore { get; init; } = AlwaysOnKeepSettings.DefaultKeepBefore;

        /// <summary>How much a clip keeps after its last sound (issue #79).</summary>
        public TimeSpan KeepAfter { get; init; } = AlwaysOnKeepSettings.DefaultKeepAfter;

        /// <summary>How long a quiet stretch closes a clip (issue #79); a shorter pause stays inside it.</summary>
        public TimeSpan SilenceGap { get; init; } = AlwaysOnKeepSettings.DefaultSilenceGap;

        /// <summary>The three keep settings as the keeper takes them.</summary>
        public KeepWindows Windows => new(KeepBefore, KeepAfter, SilenceGap);

        /// <summary>The most disk the clips may use, in bytes. Zero means no cap.</summary>
        public long CapBytes { get; init; } = 5L * 1024 * 1024 * 1024;

        /// <summary>Where finished clips are written, one MP4 each.</summary>
        public string ClipsFolder { get; init; } = DefaultClipsFolder;

        /// <summary>Where the pieces and the per-clip holding folders live while they are decided.</summary>
        public string WorkFolder { get; init; } = DefaultWorkFolder;

        /// <summary>Always-on frame rate. Lower than a normal recording's, measured lighter (see
        /// <see cref="AlwaysOnArgs.EncoderPreference"/>).</summary>
        public int Fps { get; init; } = 10;

        /// <summary>The product's piece length, in seconds; the page states the keeper's limit against it.</summary>
        public const int DefaultPieceSeconds = 60;

        /// <summary>The length of one piece. Sixty seconds in the product; tests shorten it.</summary>
        public int PieceSeconds { get; init; } = DefaultPieceSeconds;

        /// <summary>The forced keyframe interval (issue #79): where a clip's first piece can be cut
        /// losslessly. A piece must be a whole number of them.</summary>
        public int KeyframeSeconds { get; init; } = AlwaysOnArgs.DefaultKeyframeSeconds;

        public string PieceFolder => Path.Combine(WorkFolder, "pieces");
        public string PendingFolder => Path.Combine(WorkFolder, "pending");
        public string StatsFile => Path.Combine(WorkFolder, "today.json");

        /// <summary>The clips this engine wrote, one file name per line - the only files the cap may delete.</summary>
        public string ClipLedger => Path.Combine(WorkFolder, "clips.txt");

        /// <summary>Kept pieces that could not be read, set aside rather than deleted.</summary>
        public string UnreadableFolder => Path.Combine(WorkFolder, "unreadable");

        /// <summary>What a planned stop leaves for the next start (issue #86): the clip left open and the
        /// sound log behind the pieces still to be decided. Consumed - deleted - by the start that reads it.</summary>
        public string HandoverFile => Path.Combine(WorkFolder, "handover.json");

        public static string DefaultClipsFolder => ClipsFolderFor(null, RecordingPaths.Root);

        /// <summary>
        /// Where always-on clips go (issue #264, decision 2): the owner's own "Save clips to" folder when
        /// one is set, else &lt;recordings folder&gt;\AlwaysOn - so the default clips folder follows a
        /// changed recordings folder and a custom one is left alone. Pure.
        /// </summary>
        public static string ClipsFolderFor(string? customClipsFolder, string recordingsRoot) =>
            string.IsNullOrWhiteSpace(customClipsFolder) ? Path.Combine(recordingsRoot, "AlwaysOn") : customClipsFolder!;

        /// <summary>
        /// The clips folder for "Open clips folder", created when it does not exist yet - EXCEPT that the
        /// default clips folder lives under the recordings root, and creating it would create a missing
        /// CONFIGURED recordings folder with it (issue #264, AC10; review gate on PR #265). So with no
        /// custom clips folder the recordings root must be there first (<see cref="RecordingsFolderSetting.RequireRoot"/>
        /// throws with the missing-folder sentence when it is not). A custom clips folder is the owner's
        /// own choice outside that rule and is created as before.
        /// </summary>
        public static string PrepareClipsFolderToOpen(string? customClipsFolder)
        {
            Log.Info($"[AlwaysOnOptions] PrepareClipsFolderToOpen: custom={(string.IsNullOrWhiteSpace(customClipsFolder) ? "(none)" : customClipsFolder)}");
            string folder = string.IsNullOrWhiteSpace(customClipsFolder)
                ? ClipsFolderFor(null, RecordingsFolderSetting.RequireRoot("open clips folder"))
                : customClipsFolder!;
            Directory.CreateDirectory(folder);
            Log.Info($"[AlwaysOnOptions] PrepareClipsFolderToOpen: {folder}");
            return folder;
        }

        public static string DefaultWorkFolder => Path.Combine(AppDataPaths.Root, "alwayson");

        /// <summary>The always-on event history (issue #77): its own file under the work folder, kept
        /// across runs and across the setups a run may use.</summary>
        public static string DefaultHistoryFile => Path.Combine(DefaultWorkFolder, AlwaysOnHistory.FileName);

        public override string ToString() =>
            $"setup=\"{SetupName}\" capture={Capture} mic={(DshowMic ?? "(none)")} system={RecordSystem} "
            + $"counts={Counts} threshold={(ThresholdDb.HasValue ? ThresholdDb.Value.ToString("0.#") + " dBFS" : "auto")} "
            + $"before={KeepBefore.TotalSeconds:0.#}s after={KeepAfter.TotalSeconds:0.#}s gap={SilenceGap.TotalSeconds:0.#}s "
            + $"cap={CapBytes / 1024.0 / 1024 / 1024:0.##}GB fps={Fps} piece={PieceSeconds}s keyframe={KeyframeSeconds}s clips={ClipsFolder}";
    }
}
