using System;
using System.Collections.Generic;

namespace AgentEyes.Housekeeping
{
    /// <summary>
    /// What the Housekeeper is allowed to do (issues #55, #56).
    ///
    /// AgentEyes is an always-on recorder that has never reduced its own footprint. Measured on
    /// 2026-09-18, one machine's recordings root held 52.9 GiB across 43 recordings, of which the
    /// durable readable record - transcripts, walkthrough pages, manifests, thumbnails - was 11 MB.
    /// Everything else was raw capture, preserved backups, and extracted frames. These are the knobs
    /// on the pass that fixes that, carried as a value object so the PLANNER stays pure and testable:
    /// nothing here reads a file or starts a process.
    /// </summary>
    internal sealed class HousekeepingSettings
    {
        /// <summary>
        /// Master switch. False means the pass does nothing at all - it does not even look.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// When true the pass PLANS and REPORTS and changes nothing on disk.
        ///
        /// False by default since issue #235. It shipped true (issues #55, #56) so a destructive pass
        /// nobody had watched could not act; the owner ruled on 2026-11-28 that real deletion is the
        /// default, with the Storage tab's "Preview what will be deleted" (a report-only pass on
        /// demand) as the safety valve instead of a report-only release.
        /// </summary>
        public bool ReportOnly { get; set; }

        /// <summary>
        /// How old a recording must be, in days, before the preserved originals named in its
        /// manifest's <c>OriginalFiles</c> are deleted (Tier 3). Zero or less turns it off.
        ///
        /// Issue #235: the owner ruled (2026-11-28) that after the large-file age only the small
        /// files stay, so the app sets this to the SAME value as <see cref="KeepVideoDays"/> - the
        /// separate 30-day preserved-original window is no longer a user-facing concept. It stays a
        /// separate knob here so the CLI and the tests can still tune the two independently.
        /// </summary>
        public int PreservedOriginalDays { get; set; } = 7;

        /// <summary>
        /// How much of an ffmpeg log to keep when truncating it. The tail is where a failure is, and
        /// one real recording's <c>raw.mp4.ffmpeg.log</c> was 3.6 MB of per-frame progress lines.
        /// </summary>
        public long LogTailBytes { get; set; } = 40 * 1024;

        /// <summary>
        /// Whether the preserved audio transcode (Tier 1) must be BIT-EXACT.
        ///
        /// True - the default - transcodes to WavPack, which round-trips 48 kHz stereo 32-bit float
        /// PCM bit for bit: 40.2% of the WAV size, verified by comparing the decoded stream hash of
        /// the source and the output.
        ///
        /// False transcodes to FLAC instead, which is considerably smaller - 20.8% - and is NOT
        /// bit-exact for this audio, and the difference is measured rather than theoretical. ffmpeg's
        /// FLAC encoder cannot hold 32-bit float; asked to encode this track it writes
        /// <c>bits_per_raw_sample=24</c>, discarding the low 8 bits. In a real two-minute slice of
        /// system audio 22.7% of samples had a non-zero low byte, so bits that exist are lost. It is
        /// far below anything audible, and for the cleaned-versus-raw comparison these files exist for
        /// (issue #83) 24 bits is beyond sufficient - but it is still a reduction in the fidelity of
        /// an archive the owner did not ask to be reduced, so it is opt-in and never the default.
        ///
        /// Either way the transcode is RECORDED in the manifest, including which of these two it was,
        /// so what happened to a preserved original is answerable from the record rather than inferred.
        /// </summary>
        public bool PreservedAudioMustBeBitExact { get; set; } = true;

        /// <summary>
        /// The encoder and container for a bit-exact transcode. WavPack compression level 1 is the
        /// measured sweet spot: 40.2% of the WAV at 109 times realtime, where level 6 reaches only
        /// 39.7% at 3 times realtime. At level 1 the whole 27.78 GiB of preserved audio on the
        /// machine this was measured on converts in about eleven minutes of background work.
        /// </summary>
        public string BitExactCodec { get; set; } = "wavpack";
        public int BitExactCompressionLevel { get; set; } = 1;
        public string BitExactExtension { get; set; } = ".wv";

        /// <summary>The encoder and container when <see cref="PreservedAudioMustBeBitExact"/> is
        /// false. FLAC compression level 8; see that property for what is given up.</summary>
        public string SmallerCodec { get; set; } = "flac";
        public int SmallerCompressionLevel { get; set; } = 8;
        public string SmallerExtension { get; set; } = ".flac";

        /// <summary>The extension the preserved audio will be transcoded into, given the above.</summary>
        public string PreservedAudioExtension =>
            PreservedAudioMustBeBitExact ? BitExactExtension : SmallerExtension;

        /// <summary>The encoder name to pass to ffmpeg, given the above.</summary>
        public string PreservedAudioCodec =>
            PreservedAudioMustBeBitExact ? BitExactCodec : SmallerCodec;

        /// <summary>The compression level to pass to ffmpeg, given the above.</summary>
        public int PreservedAudioCompressionLevel =>
            PreservedAudioMustBeBitExact ? BitExactCompressionLevel : SmallerCompressionLevel;

        /// <summary>
        /// False skips Tier 1 entirely - the preserved audio is left as it is.
        ///
        /// It exists because the two halves of this pass cost wildly different things. The deletes and
        /// truncations are instant and free; re-encoding 28 GB of preserved audio and verifying every
        /// byte of it against its source is half an hour of processor and disk. A machine that wants
        /// the free space now, or that should not spend the processor at all, turns this off and still
        /// gets every other tier.
        /// </summary>
        public bool TranscodePreservedAudio { get; set; } = true;

        /// <summary>
        /// Convert extracted walkthrough frames from PNG to JPEG once a recording is this many days
        /// old (Tier 2). Zero or less turns it off.
        ///
        /// Seven days rather than immediately because a fresh recording is the one being looked at, and
        /// a frame re-encoded under the reader is a needless surprise. The frames are the single largest
        /// item in a mature library - 11.52 GB in 18,823 files on the machine this was measured on,
        /// against 5.25 GB of actual video.
        /// </summary>
        public int FrameDays { get; set; } = 7;

        /// <summary>
        /// JPEG quality for a converted frame, 1 to 100. 88 keeps screen text crisp; the frames measured
        /// 22% to 50% of their PNG size across real recordings at a comparable setting.
        ///
        /// It is the System.Drawing scale, where higher is better - NOT ffmpeg's inverted -q:v scale,
        /// where 2 is near-transparent and 31 unusable. The encoder moved in-process for speed and the
        /// number changed meaning with it, so a 4 here would now mean "destroy the frame".
        /// </summary>
        public int FrameJpegQuality { get; set; } = 88;

        /// <summary>
        /// False leaves the frames alone.
        ///
        /// Worth knowing before turning it on: a frame is a DERIVED artifact. Package extracts frames
        /// from recording.mp4 at the interval the manifest records, so as long as the recording exists a
        /// lost or degraded frame can be made again. That is what makes re-encoding them acceptable at
        /// all - the same reasoning would not justify touching the video.
        /// </summary>
        public bool ConvertFramesToJpeg { get; set; } = true;

        /// <summary>
        /// The LARGE-FILE age (issues #59, #235): how old a recording must be, in days, before its
        /// large files go and the recording decays to its source of truth - transcript, title,
        /// summary, walkthrough text, manifest, thumbnail. Zero or less turns it off.
        ///
        /// What goes at this age: the composed video (or, for an audio recording, its audio file),
        /// the composition inputs, the extracted walkthrough frames, and the ffmpeg logs. The
        /// preserved originals go at <see cref="PreservedOriginalDays"/>, which the app sets to the
        /// same value. It is ONE-WAY: the video is what the frames regenerate from.
        ///
        /// The owner's ruling, 2026-11-28 (issue #235): 7 days, settable in the Storage tab. This
        /// supersedes the 30-day ruling of 2026-09-19, and the clamp that forced this age up to the
        /// preserved-original window is gone - 7 days means 7 days for every large file.
        /// </summary>
        public int KeepVideoDays { get; set; } = 7;

        /// <summary>
        /// The WHOLE-RECORDING age (issue #235): how old a recording must be, in days, before its
        /// entire folder is deleted, transcript included. Zero or less turns it off. The owner's
        /// ruling, 2026-11-28: 365 days, settable in the Storage tab. A pinned recording
        /// (manifest Keep) is never deleted, at any age.
        /// </summary>
        public int DeleteRecordingDays { get; set; } = 365;

        /// <summary>
        /// The folders AgentEyes' own Capture-tab screenshots are saved in (issue #235). Files in
        /// them named <c>AgentEyes_yyyy-MM-dd_HHmmss_WxH.png</c> - and ONLY those - are deleted once
        /// they are <see cref="KeepVideoDays"/> old. Empty means no capture cleanup.
        /// </summary>
        public IReadOnlyList<string> CaptureFolders { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Folders the capture cleanup must never touch, whatever <see cref="CaptureFolders"/> says -
        /// the Windows Screenshots known folder, which other tools share (issue #235).
        /// </summary>
        public IReadOnlyList<string> ProtectedCaptureFolders { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Check a pair of ages the user typed (issue #235). Returns null when they are valid, or the
        /// message to show. Neither may be negative, and the whole-recording age must be 0 (never)
        /// or at least the large-file age - a recording cannot be deleted before its large files are.
        /// </summary>
        public static string? ValidateAges(int largeFileDays, int deleteRecordingDays)
        {
            if (largeFileDays < 0) return "The days before video, audio and screenshots are deleted cannot be negative (use 0 for never).";
            if (deleteRecordingDays < 0) return "The days before the whole recording is deleted cannot be negative (use 0 for never).";
            if (deleteRecordingDays != 0 && deleteRecordingDays < largeFileDays)
            {
                return $"The whole recording cannot be deleted after {deleteRecordingDays} day(s) while its large files "
                     + $"are kept for {largeFileDays}. Use {largeFileDays} or more, or 0 for never.";
            }
            return null;
        }

        /// <summary>
        /// A footprint ceiling in bytes, or 0 for none. Past the ceiling the OLDEST unpinned
        /// recordings are treated as having reached <see cref="PreservedOriginalDays"/> early, because
        /// an age rule on its own does not protect a disk from one very long capture.
        /// </summary>
        public long CeilingBytes { get; set; }
    }
}
