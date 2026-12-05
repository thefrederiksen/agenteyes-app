using System;

namespace AgentEyes.LiveNames
{
    /// <summary>
    /// The tuning values of the live-names trial (issue #270), named in one place.
    ///
    /// These are STARTING VALUES from the research on issue #268 (one 55-minute meeting, i7-13700, CPU
    /// only), not requirements: the issue flags every one of them as an assumption. Keeping them as
    /// named constants is what lets the trial be re-tuned from the live-names.json it writes without
    /// hunting for magic numbers.
    /// </summary>
    internal static class LiveNamesSettings
    {
        /// <summary>The rate Whisper wants: every stream is resampled to 16 kHz mono first.</summary>
        public const int SampleRate = 16000;

        /// <summary>A piece ends after this much continuous silence.</summary>
        public const double PieceSilenceSeconds = 0.5;

        /// <summary>A piece never runs longer than this; a longer stretch of speech is cut here.</summary>
        public const double MaxPieceSeconds = 10.0;

        /// <summary>
        /// The RMS level (0..1 full scale) a 20 ms frame must reach to count as voice. About -42 dBFS:
        /// below ordinary speech on a desk microphone and on call audio, above a quiet room.
        /// </summary>
        public const float VoiceRmsThreshold = 0.008f;

        /// <summary>The VAD's frame length in seconds (20 ms).</summary>
        public const double FrameSeconds = 0.02;

        /// <summary>
        /// A piece with less voiced audio than this is a click or a cough, not speech, and is dropped
        /// before it reaches Whisper (which tends to invent words for such fragments).
        /// </summary>
        public const double MinVoicedSeconds = 0.25;

        /// <summary>
        /// Pieces waiting for the transcriber. If the worker ever falls this far behind, the oldest
        /// waiting piece is dropped and counted - a live view that is minutes late is no use, and an
        /// unbounded queue would grow memory for the whole meeting.
        /// </summary>
        public const int MaxQueuedPieces = 60;

        /// <summary>About every this many seconds of new live text, one name-finding call.</summary>
        public const double NameFindIntervalSeconds = 30.0;

        /// <summary>At most one new card per this many seconds.</summary>
        public const double CardSpacingSeconds = 60.0;

        /// <summary>At most this many cards visible; the oldest drops off.</summary>
        public const int MaxVisibleCards = 5;

        /// <summary>A candidate heard in at least this many separate pieces is confirmed.</summary>
        public const int PiecesToConfirm = 2;

        /// <summary>Known names come from recordings that started within this many hours.</summary>
        public const double KnownNamesLookbackHours = 12.0;

        /// <summary>How much of each earlier transcript the known-names call sees.</summary>
        public const int KnownNamesCharsPerRecording = 12000;

        /// <summary>How much earlier-meeting text one known-names call sees in total.</summary>
        public const int KnownNamesTotalChars = 48000;

        /// <summary>Per-attempt budget of a name-finding chat call. A late answer is still useful.</summary>
        public static readonly TimeSpan ChatTimeout = TimeSpan.FromSeconds(60);

        /// <summary>The most pieces one name-finding call carries (about 10 minutes of speech). A
        /// longer backlog is sent oldest first over several calls, never skipped.</summary>
        public const int MaxBatchPieces = 120;

        /// <summary>
        /// After a switch-off or a stop, how long the run may spend transcribing the pieces it already
        /// holds (including the one in progress, flushed at the stop) before it is cut short. base.en
        /// takes about 1.4 s for a full 10 s piece on the research machine. A name-finding call in
        /// flight is cancelled at the stop, so it never holds the run open.
        /// </summary>
        public static readonly TimeSpan StopDrainTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The same drain when the RECORDING stops or is discarded. Shorter, because the recorder's
        /// stop waits on it before it returns to idle: enough for the flushed piece in progress
        /// (at most 10 s of speech, about 1.4 s to transcribe) on a worker that is keeping up. A
        /// backlog beyond that is cut short, counted in the app log, and not transcribed.
        /// </summary>
        public static readonly TimeSpan RecordingStopDrainTimeout = TimeSpan.FromSeconds(3);

        /// <summary>
        /// How long the recording's stop waits for its live-names runs to end. Longer than both
        /// drains, so a run that drains normally (including one switched off just before the stop) has
        /// ended before live-names.json is written. A run somehow still going at this point means NO
        /// file and an error in the log - never a file written before its run ended.
        /// </summary>
        public static readonly TimeSpan WorkerStopTimeout = TimeSpan.FromSeconds(15);

        /// <summary>The Whisper model, by its GGML name. Issue #270: base.en on CPU.</summary>
        public const string ModelName = "base.en";

        /// <summary>Whisper threads: half the logical processors, between 1 and 8 (the research ran 8).</summary>
        public static int WhisperThreads => Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

        /// <summary>The file the trial log is written to, in the recording folder.</summary>
        public const string LogFileName = "live-names.json";
    }
}
