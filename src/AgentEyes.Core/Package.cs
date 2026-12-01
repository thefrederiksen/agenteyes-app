using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AgentEyes.Packaging;
using AgentEyes.Video;

namespace AgentEyes
{
    /// <summary>
    /// Phase 4: turn a finished recording into a readable walkthrough, fully in-process.
    ///   - Locate audio (audio.wav from Mode A, or extracted from recording.mp4 via ffmpeg).
    ///   - Transcribe with Whisper.net -> transcript.json + transcript.txt.
    ///   - For video recordings, extract content-change frames.
    ///   - Assemble walkthrough.html interleaving screenshots/frames with transcript by offset.
    ///
    /// Accepts either a recording directory (with manifest.json) or a bare video file;
    /// a bare video gets a sibling "&lt;stem&gt;_walkthrough" directory with a synthesized
    /// manifest, then the normal pipeline applies.
    /// </summary>
    internal static class Package
    {
        public static int Run(string path, double intervalSeconds = 5.0, double? sceneThreshold = null,
            bool? extractFrames = null)
        {
            Log.Info($"[Package] Run: path={path}");

            // Issue #264 (QA round 3): a walkthrough build runs Whisper for minutes and then writes
            // transcript.*, walkthrough.html and shots/ into the recording's folder. It holds the
            // recordings root for the whole build, so a recordings-folder move cannot begin while it
            // runs (the Move window names it) and it is refused, with the reason, while a move runs.
            // Nests inside the post-recording hold when the background pipeline calls it.
            using var rootWork = RecordingGuard.EnterRootWork($"walkthrough build ({Path.GetFileName(Path.TrimEndingDirectorySeparator(path))})");
            int code = BuildStep(path, intervalSeconds, sceneThreshold, extractFrames);
            Log.Info($"[Package] Run: done path={path}, exit={code}");
            return code;
        }

        /// <summary>
        /// The build itself (path, interval, scene threshold, extract frames), run by <see cref="Run"/>
        /// while it holds the recordings root. Replaceable so a test can stand inside the held region
        /// without Whisper or ffmpeg (issue #264); production always runs <see cref="Build"/>, and
        /// <see cref="RestoreDefaultSteps"/> puts it back.
        /// </summary>
        internal static Func<string, double, double?, bool?, int> BuildStep = Build;

        /// <summary>Puts the production build step back. For tests that inject an observable step.</summary>
        internal static void RestoreDefaultSteps() => BuildStep = Build;

        private static int Build(string path, double intervalSeconds, double? sceneThreshold, bool? extractFrames)
        {
            string dir;
            if (File.Exists(path))
            {
                dir = PrepareBareVideo(Path.GetFullPath(path));
            }
            else if (Directory.Exists(path))
            {
                if (!File.Exists(Path.Combine(path, "manifest.json")))
                {
                    throw new UsageException(
                        $"no manifest.json in {path}. To package a bare video, pass the video file itself: agenteyes package <video.mp4>");
                }
                dir = path;
            }
            else
            {
                throw new UsageException($"recording directory or video file not found: {path}");
            }

            return RunAsync(dir, intervalSeconds, sceneThreshold, extractFrames).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Bare video file -> a sibling "&lt;stem&gt;_walkthrough" directory with a synthesized
        /// manifest pointing back at the video. Idempotent: an existing manifest is kept,
        /// so re-packaging the same video reuses the directory.
        /// </summary>
        private static string PrepareBareVideo(string videoPath)
        {
            string dir = WalkthroughDirFor(videoPath);
            Directory.CreateDirectory(dir);

            if (!File.Exists(Path.Combine(dir, "manifest.json")))
            {
                double duration = MediaProbe.DurationSeconds(videoPath);
                var manifest = SynthesizeManifest(
                    Path.GetFileName(videoPath), duration, File.GetLastWriteTimeUtc(videoPath));
                ManifestStore.Replace(dir, manifest);
                Console.WriteLine($"  bare video: artifacts go to {dir}");
            }
            return dir;
        }

        internal static string WalkthroughDirFor(string videoPath) =>
            Path.Combine(Path.GetDirectoryName(videoPath)!,
                Path.GetFileNameWithoutExtension(videoPath) + "_walkthrough");

        internal static Manifest SynthesizeManifest(string videoFileName, double durationSeconds, DateTime createdUtc) => new()
        {
            Mode = "video",
            Label = Path.GetFileNameWithoutExtension(videoFileName),
            CreatedUtc = createdUtc.ToString("o"),
            DurationSeconds = Math.Round(durationSeconds, 2),
            VideoFile = "../" + videoFileName,
        };

        /// <summary>
        /// Issue #128: throws when the recording still has a pending mux whose automatic attempts
        /// are used up, naming the count and the last recorded error. A no-op otherwise.
        /// </summary>
        internal static void RefuseExhaustedMux(string dir)
        {
            var m = Manifest.Load(dir);
            if (m.PendingMux == null || PostRecordingPlan.NeedsMux(m)) return;

            int attempts = PostRecordingState.Attempts(m, PostStage.Mux);
            string last = PostRecordingState.Get(m, PostStage.Mux)?.Error ?? "(no error recorded)";
            string msg = $"the audio mux for {Path.GetFileName(dir)} failed {attempts} time(s) and is not retried " +
                         $"automatically (limit {PostRecordingState.MaxMuxAttempts}); there is no final media to package. " +
                         $"Last error: {last}";
            Log.Error($"[Package] RefuseExhaustedMux: {msg}");
            throw new UsageException(msg);
        }

        private static async Task<int> RunAsync(string dir, double intervalSeconds, double? sceneThreshold,
            bool? extractFrames)
        {
            // Issue #77: the recording stop now defers the audio mux to the background. Complete
            // any pending mux first so the final mixed file exists before we transcribe/extract
            // frames from it. Idempotent: a no-op when nothing was deferred.
            //
            // Issue #128: but never past the mux's own retry ceiling. This call used to re-run a mux
            // that had already failed MaxMuxAttempts times - an uncounted fourth (fifth, sixth...)
            // attempt on every packaging try, which is how a stalling mux kept coming back. A mux
            // that has used its attempts is reported, not re-run.
            //
            // Issue #128 round two (D1): and never as a second writer or an uncounted attempt. QA
            // measured this call running a mux beside the app's own on the same recording.mp4, with
            // Attempts unchanged. The coordinator takes the on-disk mux lock (refused if another
            // process holds it), settles a dead earlier attempt, refuses an exhausted mux, and
            // counts the attempt before running it.
            // Issue #156: the whole command, not only its mux, stays off a recording another
            // process is still capturing - a mic-only video has no pending mux and would otherwise
            // be transcribed, and its frames extracted, from a file that is still being written.
            CaptureLock.ThrowIfLive(dir, "package");
            // Issue #156 pass 2 (D2): a recording already finalized after a crash may still carry
            // its dead capture's owner record; proven stale here, it is cleared so it stops
            // refusing every other host.
            CaptureLock.ClearStaleClaim(dir, "package");
            MuxCoordinator.RunForPackage(dir);

            var manifest = Manifest.Load(dir);
            string shotsDir = Path.Combine(dir, "shots");
            Directory.CreateDirectory(shotsDir);

            // 1) Resolve an audio source -> 16 kHz mono WAV that Whisper can read.
            string wav = ResolveAudioWav(dir, manifest);

            // 2) For video recordings, the walkthrough frames. Two modes (issue #59):
            //  - files on disk: extract content-change frames into shots/ (the behaviour before
            //    this change, still what an explicit ask produces);
            //  - served on demand (the owner's default): no files. The page asks the always-running
            //    app for each frame at its offset and the endpoint extracts it from the video, so
            //    the frame category stops existing on disk. Scene-cut selection cannot run without
            //    writing frames, so on-demand places a frame every interval seconds instead.
            var contentShots = new List<WalkthroughShot>();
            string? videoPath = FindFirst(dir, manifest.VideoFile, "recording.mp4");
            bool framesOnDisk = extractFrames ?? LocalAppConfig.WalkthroughExtractFrames;
            if (videoPath != null)
            {
                if (framesOnDisk)
                {
                    Console.WriteLine(sceneThreshold.HasValue
                        ? $"  extracting scene-cut frames (threshold {sceneThreshold}) ..."
                        : $"  extracting key frames (1 every {intervalSeconds:F0}s) ...");
                    contentShots.AddRange(ExtractContentFrames(videoPath, shotsDir, intervalSeconds, sceneThreshold));
                    Console.WriteLine($"  {contentShots.Count} frame(s)");
                }
                else
                {
                    double duration = manifest.DurationSeconds > 0
                        ? manifest.DurationSeconds
                        : MediaProbe.DurationSeconds(videoPath);
                    contentShots.AddRange(OnDemandShots(duration, intervalSeconds, new DirectoryInfo(dir).Name));
                    Console.WriteLine($"  {contentShots.Count} frame(s) served on demand (none written to disk)");
                }
            }

            // 3) Transcribe the recording through the signed-in DevThrottle account (issue #87).
            // DevThrottle is the only recording transcription path - no alternate provider. A failure
            // (not signed in, out of credits) surfaces with the exact reason.
            Console.WriteLine("  transcribing (DevThrottle, whisper-large-v3) ...");
            List<TranscriptSegment> segments;
            try
            {
                segments = await Transcriber.TranscribeWavAsync(wav);
            }
            catch (AgentEyes.DevThrottle.DevThrottleException dex)
            {
                Console.WriteLine($"  transcription FAILED: {dex.Message}");
                throw new UsageException(dex.Message, dex);
            }
            Console.WriteLine($"  {segments.Count} transcript segment(s)");

            // 3a) Dictionary corrections: the user dictionary fixes recording transcripts -
            // known misheard forms are replaced deterministically BEFORE the transcript is
            // written and before title generation, so everything downstream benefits.
            int fixes = TranscriptDictionary.Apply(segments, Transcription.DictionaryStore.Load());
            if (fixes > 0)
            {
                Console.WriteLine($"  dictionary: fixed {fixes} misheard term(s)");
                Log.Info($"transcript dictionary: {fixes} replacement(s) in {dir}");
            }

            WriteTranscript(dir, segments);

            // 3b) Short title + description from the transcript (DevThrottle chat; skipped when not
            // signed in). A naming failure must not cost the walkthrough - report and go on.
            // Issue #155: what this pass produced is held in LOCALS and applied to the manifest at
            // the end, against a fresh read - never to the copy loaded before transcription started.
            TitleGenerator.TitleResult? named = null;
            // A take (issue #230 round 2) is named by its take and gets no AI title or description.
            if (manifest.TakeId != null)
                Log.Info($"[Package] {dir} is take '{manifest.TakeId}' - no AI title or description");
            else if (segments.Count > 0 && TitleGenerator.IsConfigured)
            {
                Console.WriteLine($"  naming the recording ({TitleGenerator.Model}) ...");
                try
                {
                    named = await TitleGenerator.GenerateAsync(segments);
                    Console.WriteLine($"  title: {named.Title}  "
                        + $"({(named.Usage?.PromptTokens ?? 0) + (named.Usage?.CompletionTokens ?? 0)} tokens)");
                }
                catch (Exception ex)
                {
                    // Non-fatal by design - a naming failure must never cost the transcript. But it
                    // must not be INVISIBLE either: Console output goes nowhere in the WPF app, so the
                    // only signal used to be a recording that silently kept its preset name (#140).
                    Console.WriteLine($"  [warn] title generation failed: {ex.Message}");
                    Log.Error($"[Package] title generation FAILED for {dir}: {ex.Message} - "
                        + "the recording keeps its preset name", ex);
                }
            }

            // 4) Assemble the on-demand session shots (from the manifest) + content frames.
            var shots = ShotsForPage(manifest);
            shots.AddRange(contentShots);

            // 5) Record what this pass produced, into whatever the manifest says NOW. This runs
            // BEFORE the walkthrough is built (issue #155): the heading is the recording's name, and
            // the copy loaded before transcription started does not know about a rename made while
            // this pass was working. FinalizeManifest returns the manifest as it was written, so the
            // heading is built from the current name rather than a stale one.
            var finalized = FinalizeManifest(dir, contentShots, named);

            string title = $"AgentEyes walkthrough - {finalized.DisplayName ?? finalized.Title ?? finalized.Label}";
            string html = WalkthroughBuilder.Build(title, shots, segments);
            string walkthroughPath = Path.Combine(dir, "walkthrough.html");
            File.WriteAllText(walkthroughPath, html);
            Console.WriteLine("  assembling walkthrough (HTML) ... done");

            Console.WriteLine($"[ok] walkthrough.html + transcript.json written to {dir}");
            return 0;
        }

        /// <summary>
        /// Write what the packaging pass produced into the recording's manifest (issue #155).
        ///
        /// This is the fix for the concrete race in the issue: packaging loads a manifest, spends
        /// minutes transcribing and naming, and used to save that stale in-memory copy - erasing a
        /// rename (or an attempt counter, or a stage record) written by any other path in between.
        /// It now applies ONLY the fields this pass owns, to a manifest read inside
        /// <see cref="ManifestStore.Update"/> immediately before the write.
        ///
        /// The key frames are persisted into the shot list so every consumer reads the screenshots
        /// from one place - plugins included (docs/plugins.md promises manifest.Shots holds the
        /// extracted key frames). Without this, only manual marker shots reach the manifest and a
        /// plugin sees zero screenshots for a video recording.
        ///
        /// <paramref name="named"/> is null when naming was skipped or failed, and then the
        /// recording's existing title/description/AI cost are left exactly as they are. When it is
        /// not null, its token usage is ADDED to the recording's running AI cost rather than
        /// assigned over it (issue #155): a translation recorded before this pass must survive it.
        ///
        /// Called BEFORE walkthrough.html is written, so the caller can build the heading from the
        /// name this returns. The manifest therefore names walkthrough.html a moment before the file
        /// exists; every consumer of that field resolves it against the disk, and the alternative -
        /// a heading built from a name that may already be stale - is the defect being fixed.
        /// </summary>
        internal static Manifest FinalizeManifest(
            string dir,
            IReadOnlyList<WalkthroughShot> contentShots,
            TitleGenerator.TitleResult? named)
        {
            Log.Info($"[Package] FinalizeManifest: dir={dir}, frames={contentShots.Count}, named={(named != null)}");
            return ManifestStore.Update(dir, m =>
            {
                PersistFrames(m, contentShots);
                m.Transcript = "transcript.json";
                m.Transcripts[WebVtt.DefaultLanguage] = WebVtt.FileNameFor(WebVtt.DefaultLanguage);
                m.Walkthrough = "walkthrough.html";
                if (named != null)
                {
                    m.Title = named.Title;
                    m.Description = named.Description;
                    // Issue #155: ADDED to the recording's running AI cost, never assigned over it.
                    // Assigning was enough to lose real accounting with no concurrency at all - a
                    // translation recorded before this pass ran was simply erased.
                    m.AiCost = Ai.AiCostLedger.Add(m.AiCost, named.Usage, named.Model);
                }
            });
        }

        private static string ResolveAudioWav(string dir, Manifest manifest)
        {
            // Whisper needs 16 kHz mono. Always normalize the source (mic wav is 48k mono since issue #64;
            // mixed/system wav is 48k stereo; video has its audio in the mp4) so transcription is
            // correct regardless of how it was recorded.
            string? media = FindFirst(dir, manifest.AudioFile, "audio.wav")
                            ?? FindFirst(dir, manifest.VideoFile, "recording.mp4");
            if (media == null)
            {
                throw new UsageException($"no audio.wav or recording.mp4 to transcribe in {dir}.");
            }

            string outWav = Path.Combine(dir, "audio_16k.wav");
            Ffmpeg.Run(FfmpegArgs.ExtractWav(media, outWav), "extract audio");
            return outWav;
        }

        /// <summary>
        /// Merge the extracted key frames into <c>manifest.Shots</c> so the walkthrough,
        /// plugins, and any re-package all read the screenshots from the manifest.
        /// Idempotent: the <c>shots/frame_*</c> entries are rebuilt each run while manual
        /// marker shots are preserved; the result is ordered by offset.
        /// </summary>
        internal static void PersistFrames(Manifest manifest, IReadOnlyList<WalkthroughShot> contentShots)
        {
            // Remove this pass's own product from a previous run, in BOTH forms: extracted frame
            // files, and on-demand entries (empty File - there is no file, the frame is served from
            // the video). Marker shots the owner took during the recording have real files and are
            // never removed here.
            manifest.Shots.RemoveAll(s =>
                string.IsNullOrEmpty(s.File)
                || s.File.Replace('\\', '/').Contains("shots/frame_"));
            foreach (var cs in contentShots)
            {
                manifest.Shots.Add(new Manifest.ShotEntry
                {
                    OffsetSeconds = cs.OffsetSeconds,
                    // Empty File means "no file; the frame is served on demand from the video".
                    File = cs.ServedOnDemand ? "" : cs.RelativePath,
                });
            }
            manifest.Shots.Sort((a, b) => a.OffsetSeconds.CompareTo(b.OffsetSeconds));
        }

        /// <summary>
        /// The page's shot list from the manifest as it stands: the owner's own marker shots, each as
        /// a relative path. An entry with an EMPTY File is an earlier pass's on-demand frame
        /// (issue #59) - the fresh set the caller is about to build replaces it, and rendering it
        /// would emit an img with an empty src, which the browser resolves to the page itself.
        /// </summary>
        internal static List<WalkthroughShot> ShotsForPage(Manifest manifest)
        {
            var shots = new List<WalkthroughShot>();
            foreach (var s in manifest.Shots)
            {
                if (string.IsNullOrEmpty(s.File)) continue;
                shots.Add(new WalkthroughShot { OffsetSeconds = s.OffsetSeconds, RelativePath = s.File.Replace('\\', '/') });
            }
            return shots;
        }

        /// <summary>
        /// The shot list for a recording whose frames are served on demand (issue #59): one frame
        /// reference every <paramref name="intervalSeconds"/>, from zero to the recording's end,
        /// each pointing at the local control endpoint that extracts that frame from the video when
        /// the page asks for it. Pure - testable without a disk or a server.
        /// </summary>
        internal static List<WalkthroughShot> OnDemandShots(double durationSeconds, double intervalSeconds, string recordingId)
        {
            var result = new List<WalkthroughShot>();
            if (durationSeconds <= 0) return result;

            double step = intervalSeconds <= 0 ? 5.0 : intervalSeconds;
            for (double t = 0; t < durationSeconds; t += step)
            {
                double at = Math.Round(t, 3);
                result.Add(new WalkthroughShot
                {
                    OffsetSeconds = at,
                    RelativePath = LocalAppConfig.FrameUrl(recordingId, at),
                    ServedOnDemand = true,
                });
            }
            return result;
        }

        private static IEnumerable<WalkthroughShot> ExtractContentFrames(
            string videoPath, string shotsDir, double intervalSeconds, double? sceneThreshold)
        {
            string pattern = Path.Combine(shotsDir, "frame_%03d.png");

            if (sceneThreshold.HasValue)
            {
                Ffmpeg.Run(FfmpegArgs.SceneExtract(videoPath, sceneThreshold.Value, pattern), "scene extract");
            }
            else
            {
                Ffmpeg.Run(FfmpegArgs.IntervalExtract(videoPath, intervalSeconds, pattern), "key-frame extract");
            }

            var result = new List<WalkthroughShot>();
            var files = Directory.GetFiles(shotsDir, "frame_*.png").OrderBy(p => p).ToList();
            for (int i = 0; i < files.Count; i++)
            {
                // Interval mode gives real offsets (i * interval). Scene mode has no exact offset,
                // so group those at the end with a large pseudo-offset.
                double offset = sceneThreshold.HasValue ? 1_000_000 + i : i * intervalSeconds;
                result.Add(new WalkthroughShot
                {
                    OffsetSeconds = offset,
                    RelativePath = "shots/" + Path.GetFileName(files[i]),
                });
            }
            return result;
        }

        internal static void WriteTranscript(string dir, IReadOnlyList<TranscriptSegment> segments)
        {
            var jsonOpts = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(Path.Combine(dir, "transcript.json"),
                System.Text.Json.JsonSerializer.Serialize(segments, jsonOpts));

            using (var txt = new StreamWriter(Path.Combine(dir, "transcript.txt")))
            {
                foreach (var s in segments)
                {
                    txt.WriteLine($"[{Timecodes.Clock(TimeSpan.FromSeconds(s.StartSeconds))}] {s.Text}");
                }
            }

            // Issue #98: the subtitle-ready, cross-tool WebVTT artifact, written alongside the
            // unchanged json/txt. transcript.<lang>.vtt is the first-class transcript surface.
            string vttName = WebVtt.FileNameFor(WebVtt.DefaultLanguage);
            File.WriteAllText(Path.Combine(dir, vttName), WebVtt.Write(segments));
        }

        private static string? FindFirst(string dir, string? manifestName, string fallbackName)
        {
            if (!string.IsNullOrWhiteSpace(manifestName))
            {
                string p = Path.Combine(dir, manifestName);
                if (File.Exists(p)) return p;
            }
            string fb = Path.Combine(dir, fallbackName);
            return File.Exists(fb) ? fb : null;
        }
    }
}
