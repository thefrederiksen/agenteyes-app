using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using AgentEyes;
using AgentEyes.AlwaysOn;
using AgentEyes.Audio;
using AgentEyes.Packaging;
using AgentEyes.Video;

namespace AgentEyes.App
{
    /// <summary>
    /// Localhost-only REST control API (HttpListener). Maps HTTP requests onto the shared
    /// RecordingService so any local agent can drive the recorder. Bind is 127.0.0.1 only.
    /// </summary>
    internal sealed class RestServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly RecordingService _svc;
        private readonly int _port;
        private readonly Action<string>? _onCaptured;
        private readonly Func<string?>? _captureSaveFolder;
        private Thread? _thread;
        private volatile bool _running;

        public string Url => $"http://127.0.0.1:{_port}/";

        public RestServer(RecordingService svc, int port,
            Action<string>? onCaptured = null, Func<string?>? captureSaveFolder = null)
        {
            _svc = svc;
            _port = port;
            _onCaptured = onCaptured;
            _captureSaveFolder = captureSaveFolder;
            _listener.Prefixes.Add(Url);
        }

        /// <summary>
        /// How this server reaches housekeeping (issues #55, #56). Set by the app AFTER the
        /// RepairService is constructed, because the server starts first - the alternative was to
        /// reorder start-up around a reporting endpoint, which is the wrong thing to move.
        ///
        /// Null until then, and a request that arrives in that window is answered honestly with 503
        /// rather than with an empty report that would read as "nothing to clean".
        /// </summary>
        public Func<AgentEyes.Housekeeping.HousekeepingReport?>? HousekeepingLastReport { get; set; }

        /// <summary>Runs one pass now and returns its report, guards included.</summary>
        public Func<System.Threading.Tasks.Task<AgentEyes.Housekeeping.HousekeepingReport>>? HousekeepingRunNow { get; set; }

        /// <summary>The settings the pass would use, for the GET.</summary>
        public Func<AgentEyes.Housekeeping.HousekeepingSettings>? HousekeepingSettings { get; set; }

        /// <summary>A report-only pass on demand (issue #235): <c>POST /housekeeping/preview</c>.</summary>
        public Func<System.Threading.Tasks.Task<AgentEyes.Housekeeping.HousekeepingReport>>? HousekeepingPreviewNow { get; set; }

        /// <summary>Always-on recording (issue #66). Set by the app after construction, like the
        /// housekeeping hooks; null until then, and a request in that window gets an honest 503.</summary>
        public AlwaysOnController? AlwaysOn { get; set; }

        /// <summary>Issue #230: opens the Takes set-up window (on the UI thread). Set by the app.</summary>
        public Action? ShowTakes { get; set; }

        /// <summary>The configured save-folder override (Capture-tab Settings, null = default).</summary>
        private string? CaptureOverride => _captureSaveFolder?.Invoke();

        public void Start()
        {
            _listener.Start();
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "AgentEyes-rest" };
            _thread.Start();
            Log.Info($"REST API listening on {Url}");
        }

        private void Loop()
        {
            while (_running)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); }
                catch { if (!_running) return; else continue; }
                try { Handle(ctx); }
                catch (Exception ex) { Log.Error("rest handler", ex); Error(ctx, 500, ex.Message, "internal"); }
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            string method = ctx.Request.HttpMethod.ToUpperInvariant();
            string path = ctx.Request.Url!.AbsolutePath.TrimEnd('/');
            if (path == "") path = "/";
            Log.Info($"REST {method} {path}");

            try
            {
                switch (method, path)
                {
                    case ("GET", "/"): Json(ctx, Discovery()); return;
                    case ("GET", "/health"): Json(ctx, new { ok = true, app = "AgentEyes" }); return;
                    case ("GET", "/version"): Json(ctx, new { app = "AgentEyes", version = AppVersion() }); return;
                    case ("GET", "/status"): Json(ctx, _svc.Status()); return;
                    case ("GET", "/devices"): Json(ctx, Devices()); return;
                    case ("GET", "/recordings"): Json(ctx, Recordings(ctx)); return;
                    case ("GET", "/captures"): Json(ctx, Captures()); return;
                    case ("GET", "/presets"): Json(ctx, Presets()); return;

                    // Issue #230: the take list. POST loads one (id, title, text, targetSeconds,
                    // instructions, background per take; optional camera, mic, readingMode, screen);
                    // GET reads it back with every attempt's file and which attempt is chosen.
                    case ("GET", "/takes"): JsonText(ctx, AgentEyes.Takes.TakeStore.ToJson(AgentEyes.Takes.TakeStore.Shared.Snapshot())); return;
                    case ("POST", "/takes"):
                    {
                        using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
                        var list = AgentEyes.Takes.TakeStore.Shared.Load(AgentEyes.Takes.TakeStore.Parse(reader.ReadToEnd()));
                        JsonText(ctx, AgentEyes.Takes.TakeStore.ToJson(list));
                        return;
                    }
                    case ("POST", "/takes/choose"):
                    {
                        var b = Body(ctx);
                        string take = GetStrOrNull(b, "take") ?? throw new UsageException("\"take\" (the take id) is required.");
                        int? attempt = AgentEyes.Headless.ControlApiRequest.GetNullableInt(b, "attempt");
                        AgentEyes.Takes.TakeStore.Shared.Choose(take, attempt);
                        JsonText(ctx, AgentEyes.Takes.TakeStore.ToJson(AgentEyes.Takes.TakeStore.Shared.Snapshot()));
                        return;
                    }
                    case ("POST", "/takes/open"):
                    {
                        if (ShowTakes == null) { Error(ctx, 503, "the Takes window is not available yet - the app is still starting", "unavailable"); return; }
                        ShowTakes();
                        Json(ctx, new { opened = true });
                        return;
                    }

                    // Issues #55, #56. GET says what housekeeping is set to do and what it last did;
                    // POST runs one pass now. Both are how the first release is verified, because the
                    // default is report-only and the report is the whole deliverable.
                    case ("GET", "/housekeeping"): Json(ctx, Housekeeping()); return;
                    case ("POST", "/housekeeping/run"): Json(ctx, HousekeepingRun()); return;
                    case ("POST", "/housekeeping/preview"): Json(ctx, HousekeepingPreview()); return;

                    // Issue #66: always-on recording. Start and stop wait for the change to finish
                    // (a stop writes the clip that was being kept), so the answer is the new state.
                    case ("GET", "/always-on"): AlwaysOnStatus(ctx); return;
                    case ("POST", "/always-on/start"):
                        RequireAlwaysOn(ctx)?.StartAsync("control api").GetAwaiter().GetResult();
                        if (AlwaysOn != null) AlwaysOnStatus(ctx);
                        return;
                    case ("POST", "/always-on/stop"):
                        RequireAlwaysOn(ctx)?.StopAsync("control api").GetAwaiter().GetResult();
                        if (AlwaysOn != null) AlwaysOnStatus(ctx);
                        return;
                    // Issue #77: the event history, newest first, filtered by since= and kind=.
                    case ("GET", "/always-on/history"): AlwaysOnHistoryRoute(ctx); return;

                    case ("POST", "/screenshot"):
                    {
                        var b = Body(ctx);
                        string file = _svc.Screenshot(GetInt(b, "screen", 1), GetIntArray(b, "region"));
                        Json(ctx, new { file });
                        return;
                    }
                    case ("GET", "/capture-info"):
                    {
                        // Headless seam for #64 AC9/AC10 and #235 AC8: report the resolved save folder
                        // (the dedicated Pictures\AgentEyes folder by default, honoring OneDrive
                        // redirection) and the configured override, so QA can assert where snips land
                        // without the UI.
                        string @default = CaptureService.DefaultSaveFolder();
                        string? @override = CaptureOverride;
                        string resolved = CaptureService.ResolveSaveFolder(@override);
                        Json(ctx, new { defaultFolder = @default, configuredOverride = @override, saveFolder = resolved });
                        return;
                    }
                    case ("POST", "/capture"):
                    {
                        // Capture feature (issue #64): full-screen, a specific monitor by index, or an
                        // explicit rect, saved as a PNG into the configured save folder (default: the
                        // dedicated Pictures\AgentEyes folder, issue #235) and copied to the clipboard. This is the
                        // headless seam for the global shortcuts (which need the interactive overlay
                        // for region selection); pass an explicit region or monitor to drive it scripted.
                        var b = Body(ctx);
                        string mode = GetStr(b, "mode", "full").ToLowerInvariant();
                        string? folder = CaptureOverride;
                        CaptureInfo info;
                        if (mode == "region")
                        {
                            int[]? region = GetIntArray(b, "region");
                            if (region is not { Length: 4 })
                                throw new UsageException("mode 'region' requires a 4-element region [x,y,w,h].");
                            info = CaptureService.CaptureRegion(
                                new System.Drawing.Rectangle(region[0], region[1], region[2], region[3]), folder);
                        }
                        else if (mode is "full" or "monitor")
                        {
                            // 'full' and 'monitor' both capture a whole monitor by 1-based index; the
                            // monitor-picker (AC11) drives this with an explicit screen number.
                            info = CaptureService.CaptureFullScreen(GetInt(b, "screen", 1), folder);
                        }
                        else
                        {
                            throw new UsageException($"unknown capture mode '{mode}' (use 'full', 'monitor', or 'region').");
                        }
                        // Let the app refresh an open Capture gallery (issue #64) - same hook the
                        // shortcut path uses, so an API-driven snip shows up live too.
                        _onCaptured?.Invoke(info.File);
                        Json(ctx, new { file = info.File, width = info.Width, height = info.Height });
                        return;
                    }
                    case ("POST", "/record/start"):
                    {
                        var b = Body(ctx);
                        StartFrom(b);
                        Json(ctx, _svc.Status());
                        return;
                    }
                    // Issue #270: live names in the HUD. Both answer with the liveNames block of
                    // /status; with no recording running they are a 409 ("not recording ...").
                    case ("POST", "/live-names/on"):
                        Json(ctx, _svc.LiveNames.TurnOn());
                        return;
                    case ("POST", "/live-names/off"):
                        Json(ctx, _svc.LiveNames.TurnOff());
                        return;
                    case ("POST", "/record/shot"):
                        Json(ctx, new { file = _svc.MarkerShot() });
                        return;
                    case ("POST", "/record/stop"):
                    {
                        // RecordingStop.Keep is the ONE way the app stops a recording the user keeps
                        // (issue #151) - the same call the window Stop button, the HUD, the tray
                        // menu and tray Quit make. Nothing about the post-stop sequence is written
                        // here; bolting each new post-stop step onto individual handlers is what
                        // cost issues #141, #142 and #151. Keep returns as soon as the raw files are
                        // on disk and leaves the rest running in the background, so the response
                        // stays fast (issue #77's point).
                        var stopped = RecordingStop.Keep(_svc);
                        Json(ctx, stopped.Result);
                        return;
                    }
                    // Issue #103: import an external video into the library via the existing #100
                    // VideoImport engine (no reimplementation). Synchronous - the response carries the
                    // new recording id (AC1), so the import must finish before we answer; this mirrors
                    // the CLI 'agenteyes import'. A bad/missing path raises UsageException -> 400 (AC4).
                    case ("POST", "/import"):
                    {
                        var b = Body(ctx);
                        string src = GetStrOrNull(b, "path") ?? "";
                        var result = VideoImport.Run(src);
                        Log.Info($"REST import: id={result.Id}");
                        Json(ctx, new { id = result.Id, dir = result.Dir });
                        return;
                    }
                }

                // Parameterized read routes: /recordings/{id}[/shots|/transcript] (issue #73).
                if (method == "GET" && path.StartsWith("/recordings/", StringComparison.Ordinal)
                    && RecordingSubroute(ctx, path)) return;

                // Issue #103: parameterized write routes wiring the #101 Translator and #102
                // SubtitleBurner engines (no reimplementation).
                if (method == "POST" && path.StartsWith("/transcripts/", StringComparison.Ordinal)
                    && TranslateSubroute(ctx, path)) return;
                if (method == "POST" && path.StartsWith("/recordings/", StringComparison.Ordinal)
                    && SubtitleSubroute(ctx, path)) return;

                Error(ctx, 404, "no such endpoint: " + path, "not_found");
            }
            catch (UsageException ux)
            {
                // Map lifecycle conflicts to 409, other bad input to 400.
                bool conflict = ux.Message.Contains("already recording") || ux.Message.Contains("not recording");
                if (conflict) Error(ctx, 409, ux.Message, "conflict");
                else Error(ctx, 400, ux.Message, "bad_request");
            }
        }

        /// <summary>
        /// Handle GET /recordings/{id}, /recordings/{id}/shots, /recordings/{id}/transcript.
        /// Returns true when the path matched one of these shapes (including the 404 not_found for
        /// an unknown id); false when it is not a recordings subroute, so the caller falls through
        /// to the generic not_found.
        /// </summary>
        private bool RecordingSubroute(HttpListenerContext ctx, string path)
        {
            string[] seg = path.Substring("/recordings/".Length).Split('/');
            string id = Uri.UnescapeDataString(seg[0]);
            if (string.IsNullOrEmpty(id)) return false;

            if (seg.Length == 1)
            {
                var d = RecordingLibrary.GetDetail(id);
                if (d == null) { Error(ctx, 404, "no recording with id: " + id, "not_found"); return true; }
                Json(ctx, new
                {
                    id = d.Id, dir = d.Dir,
                    hasVideo = d.HasVideo, hasAudio = d.HasAudio, hasTranscript = d.HasTranscript,
                    // Issue #4: hasTranscript is canonical completion (transcript.json); a legacy
                    // flat transcript.txt is exposed separately so no caller mistakes it for one.
                    hasFlatTranscript = d.HasFlatTranscript,
                    // Issue #103: which languages this recording carries a subtitle-ready transcript
                    // for (the manifest per-language map, issue #98), so a caller can decide what to
                    // translate to or burn. Empty for a recording that predates the map.
                    languages = d.Manifest.Transcripts.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                    manifest = d.Manifest,
                });
                return true;
            }

            if (seg.Length == 2 && seg[1] == "shots")
            {
                var shots = RecordingLibrary.GetShots(id);
                if (shots == null) { Error(ctx, 404, "no recording with id: " + id, "not_found"); return true; }
                Json(ctx, shots.Select(s => new { file = s.File, path = s.Path, offsetSeconds = s.OffsetSeconds }));
                return true;
            }

            if (seg.Length == 2 && seg[1] == "transcript")
            {
                var t = RecordingLibrary.GetTranscript(id);
                if (t == null) { Error(ctx, 404, "no transcript for recording: " + id, "not_found"); return true; }
                Json(ctx, new
                {
                    text = t.Text,
                    segments = t.Segments.Select(g => new { start = g.Start, end = g.End, text = g.Text }),
                });
                return true;
            }

            // GET /recordings/{id}/frame/{offset}: one walkthrough frame extracted from the
            // recording's video ON DEMAND (issue #59). The walkthrough page of a recording whose
            // frames are not stored on disk asks for each frame here, so the frame category needs
            // no disk at all. The video that does not exist (expired, or an audio-only recording)
            // answers 404 with the reason - never a broken image with no explanation.
            //
            // HANDLED OFF THE LISTENER THREAD: a page can ask for hundreds of frames at once and each
            // is a full ffmpeg process; running them on the loop thread would queue /record/stop and
            // /health behind image requests for minutes. The extraction is stateless and writes a
            // GUID-named temp file, so it is safe to run concurrently.
            if (seg.Length == 3 && seg[1] == "frame")
            {
                string offset = seg[2];
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    // A queued work item is a NEW entry point, outside Loop()'s catch: an unhandled
                    // exception on a pool thread ends the always-on recorder. Everything gets an
                    // answer, and nothing gets past this net.
                    try { FrameSubroute(ctx, id, offset); }
                    catch (Exception ex)
                    {
                        Log.Error($"[RestServer] frame route for {id} at {offset}s FAILED", ex);
                        Error(ctx, 500, "the frame could not be served: " + ex.Message, "internal");
                    }
                });
                return true;
            }

            return false;
        }

        /// <summary>
        /// Serve one frame extracted from a recording's video at a given offset in seconds.
        /// Extraction is one ffmpeg invocation per request and the JPEG is never kept - the video is
        /// the storage, this is the read. The response is cacheable by content (the same recording,
        /// offset and video length always produce the same frame), so a page view costs one
        /// extraction per frame per browser session rather than per scroll.
        /// </summary>
        private void FrameSubroute(HttpListenerContext ctx, string id, string offsetText)
        {
            var d = RecordingLibrary.GetDetail(id);
            if (d == null) { Error(ctx, 404, "no recording with id: " + id, "not_found"); return; }

            string? video = null;
            if (!string.IsNullOrEmpty(d.Manifest.VideoFile)
                && File.Exists(Path.Combine(d.Dir, d.Manifest.VideoFile)))
            {
                video = Path.Combine(d.Dir, d.Manifest.VideoFile);
            }
            else if (File.Exists(Path.Combine(d.Dir, "recording.mp4")))
            {
                video = Path.Combine(d.Dir, "recording.mp4");
            }

            if (video == null)
            {
                Error(ctx, 404, "no video for recording " + id
                    + " (audio-only, or expired to its transcript)", "not_found");
                return;
            }

            if (!double.TryParse(offsetText, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double offset)
                || offset < 0)
            {
                Error(ctx, 400, "offset must be a non-negative number of seconds, got: " + offsetText, "bad_request");
                return;
            }

            try
            {
                byte[] bytes = AgentEyes.Video.VideoFrame.ExtractJpeg(video, offset);

                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "image/jpeg";
                ctx.Response.Headers[HttpResponseHeader.CacheControl] = "private, max-age=86400";
                ctx.Response.Headers[HttpResponseHeader.ETag] =
                    "\"frame-" + id + "-" + offset.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                    + "-" + new FileInfo(video).Length + "\"";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
            }
            catch (UsageException ux)
            {
                Error(ctx, 400, ux.Message, "bad_request");
            }
            catch (Exception ex)
            {
                Log.Error($"[RestServer] frame on demand for {id} at {offsetText}s FAILED", ex);
                Error(ctx, 500, "the frame could not be extracted: " + ex.Message, "extract_failed");
            }
        }

        /// <summary>
        /// Handle POST /transcripts/{id}/translate (issue #103): translate the recording's transcript
        /// into a target language via the existing #101 <see cref="Translator"/> engine (timing
        /// preserved), returning the resulting language, cue count, and produced VTT name. Returns true
        /// when the path matched this shape (including the 404 for an unknown id). Target language is
        /// taken from the body's "to" (or "language"). A missing language or engine guard raises
        /// UsageException, which the caller maps to 400 (AC4).
        /// </summary>
        private bool TranslateSubroute(HttpListenerContext ctx, string path)
        {
            string[] seg = path.Substring("/transcripts/".Length).Split('/');
            string id = Uri.UnescapeDataString(seg[0]);
            if (string.IsNullOrEmpty(id)) return false;
            if (seg.Length != 2 || seg[1] != "translate") return false;

            // Unknown id -> 404 not_found, consistent with the GET /recordings/{id} routes.
            if (RecordingLibrary.GetDetail(id) == null)
            { Error(ctx, 404, "no recording with id: " + id, "not_found"); return true; }

            var b = Body(ctx);
            string lang = GetStrOrNull(b, "to") ?? GetStrOrNull(b, "language") ?? "";
            if (string.IsNullOrWhiteSpace(lang))
                throw new UsageException("translate needs a target language: POST body { \"to\": \"tr\" }.");

            var result = Translator.Run(id, lang);
            Log.Info($"REST translate: id={result.Id}, lang={result.Language}, cues={result.CueCount}");
            Json(ctx, new
            {
                id = result.Id,
                dir = result.Dir,
                language = result.Language,
                cues = result.CueCount,
                vtt = WebVtt.FileNameFor(result.Language),
            });
            return true;
        }

        /// <summary>
        /// Handle POST /recordings/{id}/subtitle (issue #103): burn the recording's
        /// transcript.&lt;lang&gt;.vtt into a new subtitled MP4 via the existing #102
        /// <see cref="SubtitleBurner"/> engine, returning the output file name. Returns true when the
        /// path matched this shape (including the 404 for an unknown id). Language is taken from the
        /// body's "language" (or "lang"). A missing language or engine guard (no such VTT, no video)
        /// raises UsageException, which the caller maps to 400 (AC4).
        /// </summary>
        private bool SubtitleSubroute(HttpListenerContext ctx, string path)
        {
            string[] seg = path.Substring("/recordings/".Length).Split('/');
            string id = Uri.UnescapeDataString(seg[0]);
            if (string.IsNullOrEmpty(id)) return false;
            if (seg.Length != 2 || seg[1] != "subtitle") return false;

            // Unknown id -> 404 not_found, consistent with the GET /recordings/{id} routes.
            if (RecordingLibrary.GetDetail(id) == null)
            { Error(ctx, 404, "no recording with id: " + id, "not_found"); return true; }

            var b = Body(ctx);
            string lang = GetStrOrNull(b, "language") ?? GetStrOrNull(b, "lang") ?? "";
            if (string.IsNullOrWhiteSpace(lang))
                throw new UsageException("subtitle needs a language: POST body { \"language\": \"tr\" }.");

            var result = SubtitleBurner.Run(id, lang);
            Log.Info($"REST subtitle: id={result.Id}, lang={result.Language}, output={result.OutputFile}");
            Json(ctx, new
            {
                id = result.Id,
                dir = result.Dir,
                language = result.Language,
                output = result.OutputFile,
            });
            return true;
        }

        private void StartFrom(JsonElement b)
        {
            // Optional "preset" shorthand supplies the defaults; explicit fields still override.
            CapturePreset? preset = null;
            string? presetName = GetStrOrNull(b, "preset");
            if (presetName != null)
            {
                var all = PresetStore.Load();
                preset = all.FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase))
                         ?? all.FirstOrDefault(p => p.Id == presetName);
                if (preset == null) throw new UsageException($"no preset named '{presetName}'");
            }

            string mode = GetStr(b, "mode", preset?.Mode ?? "video").ToLowerInvariant();
            int screen = GetInt(b, "screen", preset?.MonitorIndex ?? 1);
            var src = RecordingService.ParseSource(GetStr(b, "source", preset?.Source ?? "mic")); // issue #124: mic-only default
            string? mic = GetStrOrNull(b, "mic") ?? preset?.Mic;
            int[]? region = GetIntArray(b, "region") ?? (preset?.UseRegion == true ? preset.Region : null);
            int fps = GetInt(b, "fps", preset?.Fps ?? 30);
            // Issue #28: same precedence as "mic" - an explicit body field overrides the preset, and
            // an absent one falls back to the preset's saved camera (null = no camera track).
            string? camera = GetStrOrNull(b, "camera") ?? preset?.Camera;
            int cameraFps = GetInt(b, "cameraFps", preset?.CameraFps ?? 30);
            var opts = new AudioMixOptions
            {
                NoiseSuppression = GetBool(b, "denoise", preset?.Denoise ?? true),
                // Issue #83: absent "gate" -> the preset's explicit choice, else the source default
                // (mic-only OFF since it has no speaker bleed to tame; mixed/system ON).
                NoiseGate = GetBool(b, "gate", preset?.Gate ?? GateDefaults.For(src)),
                VoiceLeveling = GetBool(b, "level", preset?.Level ?? true),
                MicGain = GetDouble(b, "micVol", preset?.MicVol ?? 100) / 100.0,
                SystemGain = GetDouble(b, "sysVol", preset?.SysVol ?? 70) / 100.0,
            };

            if (mode == "shot") throw new UsageException("preset is screenshot mode - use POST /screenshot instead");
            if (mode == "audio")
            {
                _svc.StartAudio(screen, src, mic, opts);
                return;
            }
            if (mode == RecordingService.CameraOnlyMode)
            {
                // Issue #117: camera + microphone, no screen. Issue #229: optional exact camera size.
                _svc.StartCamera(src, mic, camera, cameraFps,
                    AgentEyes.Headless.ControlApiRequest.GetNullableInt(b, "cameraWidth"), AgentEyes.Headless.ControlApiRequest.GetNullableInt(b, "cameraHeight"),
                    GetStrOrNull(b, "label"));
                return;
            }

            // Issue #47: the framing follows the same precedence as everything else here - the named
            // preset's own choice first, then the persisted overlay config - so a recording started
            // over the API records the framing it was actually laid out with, and the composed video
            // has a layout to render.
            AgentEyes.Preview.CameraOverlaySettings? overlay = string.IsNullOrWhiteSpace(camera)
                ? null
                : (preset?.Overlay ?? HudOverlayConfig.Read(Config.Load()));
            _svc.StartVideo(screen, src, mic, region, opts, fps, camera, cameraFps, overlay);
        }

        private static object Presets() => PresetStore.Load().Select(p => new
        {
            p.Id, p.Name, p.Note, p.MonitorIndex, p.UseRegion, p.Region,
            p.Source, p.Mic, p.Denoise, p.Gate, p.Level, p.MicVol, p.SysVol, p.Mode, p.Fps,
            p.Camera, p.CameraFps,
        });

        /// <summary>
        /// What housekeeping is configured to do, and what it last did. Returns the settings even
        /// before a pass has run, because "what would this do to my recordings" is answerable without
        /// running it - and answering it is how the owner decides to turn report-only off.
        /// </summary>
        private object Housekeeping()
        {
            var settings = HousekeepingSettings?.Invoke();
            if (settings is null) return new { available = false, reason = "housekeeping is not wired up yet" };

            return new
            {
                available = true,
                settings = new
                {
                    enabled = settings.Enabled,
                    reportOnly = settings.ReportOnly,
                    // Issue #235: the two ages the Storage tab sets, under the names it uses.
                    largeFileDays = settings.KeepVideoDays,
                    deleteRecordingDays = settings.DeleteRecordingDays,
                    keepVideoDays = settings.KeepVideoDays,
                    preservedOriginalDays = settings.PreservedOriginalDays,
                    captureFolders = settings.CaptureFolders,
                    protectedCaptureFolders = settings.ProtectedCaptureFolders,
                    bitExactAudio = settings.PreservedAudioMustBeBitExact,
                    preservedAudioCodec = settings.PreservedAudioCodec,
                    preservedAudioExtension = settings.PreservedAudioExtension,
                    ceilingBytes = settings.CeilingBytes,
                    logTailBytes = settings.LogTailBytes,
                },
                lastReport = HousekeepingLastReport?.Invoke(),
            };
        }

        /// <summary>
        /// Issue #235: the Storage tab's "Preview what will be deleted" over the API - one REPORT-ONLY
        /// pass with the configured ages, whatever the configured mode. Changes nothing on disk.
        /// </summary>
        private object HousekeepingPreview()
        {
            if (HousekeepingPreviewNow is null)
            {
                return new { available = false, reason = "housekeeping is not wired up yet" };
            }
            return HousekeepingPreviewNow.Invoke().GetAwaiter().GetResult();
        }

        /// <summary>
        /// Run one pass now. Synchronous to the caller on purpose: the answer IS the report, and a
        /// 202 with nothing in it would make the endpoint useless for verifying the behaviour.
        /// </summary>
        private object HousekeepingRun()
        {
            if (HousekeepingRunNow is null)
            {
                return new { available = false, reason = "housekeeping is not wired up yet" };
            }
            return HousekeepingRunNow.Invoke().GetAwaiter().GetResult();
        }

        private static object Discovery() => new
        {
            app = "AgentEyes",
            endpoints = new[]
            {
                "GET /version", "GET /health", "GET /status", "GET /devices",
                "GET /recordings {limit?, offset?}", "GET /recordings/{id}",
                "GET /recordings/{id}/shots", "GET /recordings/{id}/transcript",
                "GET /recordings/{id}/frame/{offset}",
                "GET /captures", "GET /presets",
                "GET /housekeeping", "POST /housekeeping/run", "POST /housekeeping/preview",
                "GET /takes", "POST /takes", "POST /takes/choose", "POST /takes/open",
                "GET /always-on", "POST /always-on/start", "POST /always-on/stop",
                "GET /always-on/history {since?, kind?:all|decisions|levels|problems}",
                "POST /screenshot {screen, region?}",
                "GET /capture-info",
                "POST /capture {mode:full|monitor|region, screen?, region?}",
                "POST /record/start {preset?, mode, screen, source, mic?, camera?, cameraFps?, region?, denoise?, gate?, level?, micVol?, sysVol?, fps?}",
                "POST /record/shot", "POST /record/stop",
                "POST /live-names/on", "POST /live-names/off",
                "POST /import {path}",
                "POST /transcripts/{id}/translate {to}",
                "POST /recordings/{id}/subtitle {language}",
            },
        };

        private static object Devices()
        {
            var mons = Monitors.All().Select(m => new { m.Index, m.Width, m.Height, m.Primary, m.Name });
            var mics = AudioCapture.Devices().Select(d => new { d.Number, d.Name });
            string[] dshow; try { dshow = FfmpegDevices.ListAudio().ToArray(); } catch { dshow = Array.Empty<string>(); }
            // Issue #28: the DirectShow cameras a recording can film to camera.mp4, by their exact
            // ffmpeg names. A machine with no camera reports an EMPTY array - "no cameras" is a fact
            // about the machine, not a failure of the call.
            //
            // Which is exactly why enumeration is NOT wrapped (gate defect 5). Catching the failure
            // and returning [] with HTTP 200 made a broken enumerator - ffmpeg missing, unable to
            // start, or throwing - indistinguishable from a laptop with no webcam, and it made AC1's
            // "an empty array means no camera" false. The throw reaches the request handler, which
            // answers 500 with the real message, so the caller is told what to fix instead of being
            // told a comfortable lie.
            string[] cameras = FfmpegDevices.ListVideo().ToArray();
            return new { monitors = mons, mics, dshow, cameras };
        }

        /// <summary>App product version string (e.g. "0.8.2") for GET /version.</summary>
        private static string AppVersion() =>
            typeof(RestServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        /// <summary>GET /recordings - the full library, newest-first, with limit/offset paging.</summary>
        private static object Recordings(HttpListenerContext ctx)
        {
            int limit = QInt(ctx, "limit", 50);
            int offset = QInt(ctx, "offset", 0);
            var page = RecordingLibrary.List(limit, offset);
            return new
            {
                total = page.Total,
                items = page.Items.Select(s => new
                {
                    id = s.Id, dir = s.Dir, label = s.Label, title = s.Title, mode = s.Mode,
                    durationSeconds = s.DurationSeconds, createdUtc = s.CreatedUtc, shotCount = s.ShotCount,
                    hasVideo = s.HasVideo, hasAudio = s.HasAudio, hasTranscript = s.HasTranscript,
                    hasFlatTranscript = s.HasFlatTranscript,   // issue #4: legacy flat text, not "transcribed"
                }),
            };
        }

        /// <summary>GET /captures - the capture gallery (resolved save folder), newest-first.</summary>
        private object Captures() =>
            RecordingLibrary.Captures(CaptureOverride)
                .Select(c => new { file = c.File, path = c.Path, sizeBytes = c.SizeBytes, createdUtc = c.CreatedUtc });

        /// <summary>The always-on controller, or null after answering 503 when it is not wired yet.</summary>
        private AlwaysOnController? RequireAlwaysOn(HttpListenerContext ctx)
        {
            if (AlwaysOn == null) Error(ctx, 503, "always-on is not available yet - the app is still starting", "unavailable");
            return AlwaysOn;
        }

        private void AlwaysOnStatus(HttpListenerContext ctx)
        {
            var ao = RequireAlwaysOn(ctx);
            if (ao == null) return;
            var s = ao.Status();
            var open = OpenClip(s, DateTime.UtcNow);
            Log.Info($"[RestServer] AlwaysOnStatus: state={s.State} openClipSeconds={(open == null ? "null" : open.ElapsedSeconds.ToString("0"))} "
                     + $"clipsKeptToday={s.ClipsKeptToday.Count} keepBefore={ao.Settings.AlwaysOnKeepBeforeSeconds}s "
                     + $"keepAfter={ao.Settings.AlwaysOnKeepAfterSeconds}s silenceGap={ao.Settings.AlwaysOnSilenceGapSeconds}s");
            Json(ctx, new
            {
                status = s,
                today = ao.TodaySummary(),
                busy = ao.BusyText,
                lastStartError = ao.LastStartError,
                clipsFolder = ao.ClipsFolder,
                // Issue #79: the three keep settings as saved (the ones the next start uses), in seconds.
                settings = new
                {
                    keepBeforeSeconds = ao.Settings.AlwaysOnKeepBeforeSeconds,
                    keepAfterSeconds = ao.Settings.AlwaysOnKeepAfterSeconds,
                    silenceGapSeconds = ao.Settings.AlwaysOnSilenceGapSeconds,
                },
                // Issue #70: the clip in progress (null when none) and where today's clips are.
                openClip = open == null ? null : new
                {
                    startUtc = open.StartUtc,
                    elapsedSeconds = open.ElapsedSeconds,
                    savedTo = open.SavedTo,
                    silenceGapSeconds = open.SilenceGapSeconds,
                },
                clipsKeptToday = s.ClipsKeptToday.Select(c => new { file = c.File, folder = c.Folder, path = c.Path, exists = c.Exists }),
            });
        }

        /// <summary>
        /// GET /always-on/history?since=&lt;iso&gt;&amp;kind=&lt;all|decisions|levels|problems&gt; (issue #77): the
        /// same events the History tab lists, newest first, as JSON. A kind that is not one of the four,
        /// or a since that is not a date, is a 400 with the reason - never silently "all".
        /// </summary>
        private void AlwaysOnHistoryRoute(HttpListenerContext ctx)
        {
            var ao = RequireAlwaysOn(ctx);
            if (ao == null) return;
            HistoryFilter kind;
            try { kind = AlwaysOnHistory.ParseFilter(ctx.Request.QueryString["kind"]); }
            catch (UsageException ex) { Error(ctx, 400, ex.Message); return; }
            DateTime? since = null;
            string? sinceText = ctx.Request.QueryString["since"];
            if (!string.IsNullOrWhiteSpace(sinceText))
            {
                if (!DateTime.TryParse(sinceText, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    Error(ctx, 400, $"since must be an ISO 8601 date/time (e.g. 2026-09-24T09:00:00Z), got '{sinceText}'.");
                    return;
                }
                since = parsed;
            }
            var events = ao.History.Events(since, kind);
            Log.Info($"[RestServer] AlwaysOnHistory: kind={kind} since={(since.HasValue ? since.Value.ToString("o") : "none")} -> {events.Count} events");
            Json(ctx, new
            {
                kind = kind.ToString().ToLowerInvariant(),
                since,
                count = events.Count,
                retentionDays = AlwaysOnHistory.RetentionDays,
                file = ao.History.Path,
                events = events.Select(e => new
                {
                    atUtc = e.AtUtc,
                    atLocal = e.AtLocal.ToString("yyyy-MM-dd HH:mm:ss"),
                    kind = e.Kind.ToString().ToLowerInvariant(),
                    severity = e.Severity.ToString().ToLowerInvariant(),
                    text = e.Text,
                    detail = e.Detail,
                }),
            });
        }

        /// <summary>The clip in progress in GET /always-on (issue #70), or null when none is.</summary>
        internal sealed record OpenClipInfo(DateTime StartUtc, double ElapsedSeconds, string? SavedTo, double? SilenceGapSeconds);

        /// <summary>
        /// The clip in progress, with its running time as of <paramref name="nowUtc"/> - the status
        /// snapshot's own elapsed value is as of the last keeper pass (up to 15 s old). Null when no clip
        /// is in progress.
        /// </summary>
        internal static OpenClipInfo? OpenClip(AlwaysOnStatus s, DateTime nowUtc) =>
            s.OpenClipStartUtc is DateTime start
                ? new OpenClipInfo(start, s.OpenClipElapsedAt(nowUtc)!.Value, s.ClipsFolder, s.SilenceGapSeconds)
                : null;

        /// <summary>Read an integer query-string parameter, falling back to a default.</summary>
        private static int QInt(HttpListenerContext ctx, string key, int def) =>
            int.TryParse(ctx.Request.QueryString[key], out int v) ? v : def;

        // ---- json helpers -------------------------------------------------

        private static JsonElement Body(HttpListenerContext ctx)
        {
            using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
            string text = reader.ReadToEnd();
            if (string.IsNullOrWhiteSpace(text)) return default;
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        private static string GetStr(JsonElement b, string k, string def) =>
            b.ValueKind == JsonValueKind.Object && b.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : def;
        private static string? GetStrOrNull(JsonElement b, string k) =>
            b.ValueKind == JsonValueKind.Object && b.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        private static int GetInt(JsonElement b, string k, int def) =>
            b.ValueKind == JsonValueKind.Object && b.TryGetProperty(k, out var v) && v.TryGetInt32(out int i) ? i : def;
        private static double GetDouble(JsonElement b, string k, double def) =>
            b.ValueKind == JsonValueKind.Object && b.TryGetProperty(k, out var v) && v.TryGetDouble(out double d) ? d : def;
        private static bool GetBool(JsonElement b, string k, bool def) =>
            b.ValueKind == JsonValueKind.Object && b.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : def;
        private static int[]? GetIntArray(JsonElement b, string k)
        {
            if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.Array) return null;
            return v.EnumerateArray().Select(e => e.GetInt32()).ToArray();
        }

        private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

        private static void JsonText(HttpListenerContext ctx, string json)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
        }

        private static void Json(HttpListenerContext ctx, object payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
        }

        /// <summary>
        /// Write the uniform error envelope (issue #73): { "error": message, "code": short-code }
        /// with the given HTTP status. When <paramref name="errorCode"/> is omitted it is derived
        /// from the status (400 -> bad_request, 404 -> not_found, 409 -> conflict, else internal).
        /// </summary>
        private static void Error(HttpListenerContext ctx, int code, string message, string? errorCode = null)
        {
            string c = errorCode ?? CodeFor(code);
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = message, code = c }, JsonOpts));
                ctx.Response.StatusCode = code;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
            }
            catch { }
        }

        private static string CodeFor(int status) => status switch
        {
            400 => "bad_request",
            404 => "not_found",
            409 => "conflict",
            _ => "internal",
        };

        public void Dispose()
        {
            _running = false;
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
        }
    }
}
