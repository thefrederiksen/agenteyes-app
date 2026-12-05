using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgentEyes.DevThrottle;

namespace AgentEyes.LiveNames
{
    /// <summary>The states the live-names feature reports on /status and in the HUD.</summary>
    internal static class LiveNamesState
    {
        public const string Off = "off";
        public const string Starting = "starting";
        public const string Downloading = "downloading";
        public const string Loading = "loading";
        public const string Listening = "listening";
        public const string Stopping = "stopping";
        public const string Failed = "failed";
    }

    /// <summary>Which side of the call a stream is: the microphone is "you", system sound is "them".</summary>
    internal enum LiveStream { You, Them }

    /// <summary>The live-names block of GET /status, and what the HUD panel draws.</summary>
    internal sealed class LiveNamesStatus
    {
        public bool Enabled { get; init; }
        public string State { get; init; } = LiveNamesState.Off;

        /// <summary>Seconds from the latest piece being cut to its text being ready; null before the first.</summary>
        public double? LagSeconds { get; init; }

        /// <summary>One line, or null. Shown in the panel; never stops the recording.</summary>
        public string? Error { get; init; }

        /// <summary>Visible cards, newest first.</summary>
        public IReadOnlyList<NameCard> Cards { get; init; } = Array.Empty<NameCard>();

        /// <summary>Changes whenever anything above changes; the HUD redraws only then.</summary>
        [JsonIgnore]
        public int Version { get; init; }
    }

    /// <summary>Where the live-names feature reaches the machine and the network. Tests replace them.</summary>
    internal sealed class LiveNamesSeams
    {
        public Func<Action<string>, CancellationToken, Task<ILiveSpeechToText>> LoadSpeechToText { get; init; } =
            WhisperLiveSpeechToText.LoadAsync;

        /// <summary>One chat call: the payload in, the 2xx body out. Throws on anything else.</summary>
        public Func<string, CancellationToken, Task<string>> Chat { get; init; } = ProductionChatAsync;

        public Func<string?, DateTime, IReadOnlyList<EarlierTranscript>> EarlierTranscripts { get; init; } =
            (current, now) => KnownNamesSource.ReadEarlier(RecordingPaths.Root, current, now);

        public Func<bool> SignedIn { get; init; } = () => DevThrottleAccount.IsSignedIn;
        public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

        /// <summary>How often the card queue is checked and the name-finding cadence evaluated.</summary>
        public TimeSpan Tick { get; init; } = TimeSpan.FromMilliseconds(500);

        /// <summary>Seconds between name-finding calls. <see cref="LiveNamesSettings.NameFindIntervalSeconds"/> in production.</summary>
        public double NameFindIntervalSeconds { get; init; } = LiveNamesSettings.NameFindIntervalSeconds;

        public static LiveNamesSeams Production { get; } = new();

        private static async Task<string> ProductionChatAsync(string payload, CancellationToken ct)
        {
            var (status, body) = await DevThrottleClient.PostChatAsync(payload, ct, LiveNamesSettings.ChatTimeout);
            if (status is < 200 or >= 300) throw DevThrottleClient.ErrorFrom(status, body);
            return body;
        }
    }

    /// <summary>
    /// The live-names trial (issue #270): while a recording runs and the person has switched it on,
    /// the audio the recording ALREADY captures in-process is transcribed locally and the names said
    /// in it are shown, slowly and sparsely, on the recording HUD.
    ///
    /// Owned by <see cref="RecordingService"/>, one per service; a recording begins and ends it. The
    /// pieces and their threads:
    ///  - the capture callbacks (one thread per stream) convert to 16 kHz and cut pieces at pauses -
    ///    cheap, never blocking, and never able to throw into the capture;
    ///  - ONE worker transcribes pieces in order with Whisper base.en on CPU;
    ///  - ONE finder loop shows queued cards on a steady tick and makes the name-finding chat call
    ///    about every 30 s of new text - calls never overlap, a slow call delays the next.
    ///
    /// LOGGING: the per-buffer and per-tick paths (OnAudio, Snapshot, which the HUD calls five times a
    /// second, and the converter, cutter and card rules under them) deliberately log no entry/exit
    /// line - one per 50 ms buffer would bury the log. They log their first buffer, every piece, every
    /// card, every call, every state change and every failure instead.
    ///
    /// NOTHING HERE CAN STOP OR DAMAGE THE RECORDING. It reads the samples the capture hands every
    /// listener and writes nothing the recording owns; every failure is one line in the panel, a log
    /// entry, and a stopped worker. live-names.json is written into the recording folder at the stop,
    /// only when the feature was switched on at some point in that recording.
    /// </summary>
    internal sealed class LiveNamesController
    {
        private readonly object _lock = new();
        private readonly LiveNamesSeams _seams;
        private RecordingState? _rec;
        private volatile Run? _run;

        public LiveNamesController() : this(LiveNamesSeams.Production) { }

        public LiveNamesController(LiveNamesSeams seams)
        {
            _seams = seams ?? throw new ArgumentNullException(nameof(seams));
        }

        // ---- the recording's lifetime ----------------------------------------------------------

        /// <summary>
        /// A recording started: the feature is OFF, with an empty card history.
        /// <paramref name="audioTapped"/> says whether this recording captures any audio in-process
        /// (a camera-only recording's sound is captured inside ffmpeg, where nothing here can hear it).
        /// </summary>
        public void BeginRecording(string dir, Func<double> elapsedSeconds, bool audioTapped)
        {
            Log.Info($"[LiveNames] BeginRecording: dir={dir} audioTapped={audioTapped}");
            lock (_lock)
            {
                _rec = new RecordingState(dir, elapsedSeconds, audioTapped);
                _run = null;
            }
        }

        /// <summary>
        /// The recording is ending (stop or discard): stop the worker, wait for it (bounded), and write
        /// live-names.json when the feature was on at any point. Returns the file written, or null.
        /// Blocks for at most <see cref="LiveNamesSettings.WorkerStopTimeout"/>; never call it on the
        /// UI thread.
        /// </summary>
        public string? EndRecording()
        {
            RecordingState? rec;
            Run? run;
            lock (_lock)
            {
                rec = _rec;
                run = _run;
                _run = null;
                if (rec != null && run != null)
                {
                    run.Reason = "recording stopped";
                    rec.State = LiveNamesState.Stopping;
                    rec.Version++;
                }
            }
            if (rec == null) return null;
            Log.Info($"[LiveNames] EndRecording: dir={rec.Dir} running={run != null} everOn={rec.EverOn}");

            run?.Cts.Cancel();
            // The LAST run, not only a running one: a run switched off (or failed) a moment before
            // the stop may still be ending, and its session must be closed before the log is written.
            Run? last;
            lock (_lock) last = rec.LastRun;
            if (last != null && !last.Ended.Task.Wait(LiveNamesSettings.WorkerStopTimeout))
                Log.Warn($"[LiveNames] EndRecording: the worker did not end within {LiveNamesSettings.WorkerStopTimeout.TotalSeconds:F0}s");

            LiveNamesLog? log;
            lock (_lock)
            {
                log = rec.EverOn ? rec.ToLog() : null;
                if (ReferenceEquals(_rec, rec)) _rec = null;
            }

            // Written OUTSIDE the lock: the HUD reads Snapshot() on its UI thread under that lock.
            string? written = null;
            if (log != null)
            {
                written = Path.Combine(rec.Dir, LiveNamesSettings.LogFileName);
                LiveNamesLog.Write(written, log);
            }
            Log.Info($"[LiveNames] EndRecording: done, log={written ?? "(not written - never switched on)"}");
            return written;
        }

        // ---- the switch -----------------------------------------------------------------------

        /// <summary>
        /// Switch live names on for the current recording. Returns at once (the HUD shows
        /// "Starting..." from it): the model download and load, the earlier-meeting look-up and all
        /// transcription run on background threads. Not signed in to DevThrottle is a failure shown
        /// in the panel, not an exception - the recording carries on.
        /// </summary>
        public LiveNamesStatus TurnOn()
        {
            Run run;
            lock (_lock)
            {
                var rec = _rec ?? throw new UsageException("not recording - live names run only while a recording is running");
                if (_run != null)
                {
                    Log.Info("[LiveNames] TurnOn: already on");
                    return SnapshotLocked();
                }

                if (!rec.AudioTapped)
                {
                    rec.State = LiveNamesState.Failed;
                    rec.FailError = "This recording has no live audio to listen to (its sound is captured by the camera recorder).";
                    rec.Version++;
                    Log.Warn("[LiveNames] TurnOn refused: this recording captures no audio in-process");
                    return SnapshotLocked();
                }

                rec.EverOn = true;
                run = new Run(rec, rec.Pieces.Count);
                rec.State = LiveNamesState.Starting;
                rec.FailError = null;
                rec.FinderError = null;
                rec.KnownError = null;
                rec.Sessions.Add(run.Session);
                run.Session.OnAtSeconds = Math.Round(rec.Elapsed(), 1);
                rec.Version++;
                rec.LastRun = run;
                _run = run;
            }

            Log.Info($"[LiveNames] TurnOn: starting (session {run.Session.Index}) at {run.Session.OnAtSeconds:F1}s");
            var worker = Task.Run(() => WorkerAsync(run));
            var finder = Task.Run(() => FinderLoopAsync(run));
            Task.WhenAll(worker, finder).ContinueWith(_ => OnRunEnded(run), TaskScheduler.Default);
            return Snapshot();
        }

        /// <summary>Switch live names off. Returns at once; the worker ends in the background.</summary>
        public LiveNamesStatus TurnOff()
        {
            Run? run;
            lock (_lock)
            {
                var rec = _rec ?? throw new UsageException("not recording - live names run only while a recording is running");
                run = _run;
                if (run == null)
                {
                    Log.Info("[LiveNames] TurnOff: already off");
                    return SnapshotLocked();
                }
                _run = null;
                run.Reason = "turned off";
                rec.State = LiveNamesState.Stopping;
                rec.Version++;
            }
            Log.Info("[LiveNames] TurnOff: stopping");
            run.Cts.Cancel();
            return Snapshot();
        }

        public LiveNamesStatus Snapshot()
        {
            lock (_lock) return SnapshotLocked();
        }

        private LiveNamesStatus SnapshotLocked()
        {
            var rec = _rec;
            if (rec == null) return new LiveNamesStatus();
            return new LiveNamesStatus
            {
                Enabled = _run != null,
                State = rec.State,
                LagSeconds = rec.LagSeconds,
                Error = rec.FailError ?? rec.FinderError ?? rec.KnownError,
                Cards = rec.Rules.Visible.ToList(),
                Version = rec.Version,
            };
        }

        // ---- the audio tap (capture threads) -------------------------------------------------

        /// <summary>
        /// One capture buffer. Called on the capture's own thread for every buffer of the recording, so
        /// it does nothing at all while the feature is off, and while on it only converts, cuts and
        /// queues. This is an external event handler: nothing may escape it into the capture, so a
        /// failure here ends the live-names run and leaves the recording alone.
        /// </summary>
        public void OnAudio(LiveStream stream, PcmShape shape, byte[] buffer, int count)
        {
            var run = _run;
            if (run == null || run.Cts.IsCancellationRequested) return;
            try
            {
                run.Push(stream, shape, buffer, count);
            }
            catch (Exception ex)
            {
                Fail(run, $"audio tap ({stream}): {ex.Message}", ex);
            }
        }

        // ---- the worker -----------------------------------------------------------------------

        private async Task WorkerAsync(Run run)
        {
            var ct = run.Cts.Token;
            ILiveSpeechToText? stt = null;
            try
            {
                // Checked here, not in TurnOn: reading the stored credential is disk + DPAPI work,
                // and TurnOn runs on the HUD's UI thread.
                if (!_seams.SignedIn())
                {
                    Fail(run, NotSignedIn, null);
                    return;
                }
                bool needKnown;
                lock (_lock) needKnown = run.Rec.Known == null;
                if (needKnown) run.KnownTask = LoadKnownAsync(run.Rec.Dir, ct);
                stt = await _seams.LoadSpeechToText(s => SetState(run, s), ct);
                SetState(run, LiveNamesState.Listening);
                Log.Info("[LiveNames] Worker: listening");

                await foreach (var q in run.Queue.Reader.ReadAllAsync(ct))
                {
                    string text = await stt.TranscribeAsync(q.Piece.Samples, ct);
                    ct.ThrowIfCancellationRequested();
                    double lag = Math.Round(Stopwatch.GetElapsedTime(q.CutTimestamp).TotalSeconds, 2);
                    int id;
                    lock (_lock)
                    {
                        var rec = run.Rec;
                        id = rec.NextPieceId++;
                        rec.Pieces.Add(new LivePiece
                        {
                            Id = id,
                            Stream = q.Stream == LiveStream.You ? "you" : "them",
                            Start = Math.Round(q.RecordingStart, 2),
                            End = Math.Round(q.RecordingStart + q.Piece.DurationSeconds, 2),
                            Text = text,
                            LagSeconds = lag,
                        });
                        rec.LagSeconds = lag;
                        rec.Version++;
                    }
                    // Lengths and timings only: the words stay out of the shared log.
                    Log.Info($"[LiveNames] piece {id} {(q.Stream == LiveStream.You ? "you" : "them")} "
                             + $"{q.RecordingStart:F1}s+{q.Piece.DurationSeconds:F1}s lag={lag:F2}s chars={text.Length}");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Switched off, or the recording stopped. OnRunEnded logs the stop.
            }
            catch (Exception ex)
            {
                Fail(run, "speech: " + ex.Message, ex);
            }
            finally
            {
                stt?.Dispose();
            }
        }

        private async Task FinderLoopAsync(Run run)
        {
            var ct = run.Cts.Token;
            var clock = Stopwatch.StartNew();
            double lastCallEnd = 0;
            int cursor = run.FirstPieceIndex;
            bool knownAbsorbed = false;

            try
            {
                while (true)
                {
                    await Task.Delay(_seams.Tick, ct);

                    NameCard? card;
                    int visible;
                    lock (_lock)
                    {
                        card = run.Rec.Rules.Tick();
                        visible = run.Rec.Rules.Visible.Count;
                        if (card != null) run.Rec.Version++;
                    }
                    if (card != null)
                        Log.Info($"[LiveNames] card shown at {card.ShownAtSeconds:F1}s ({card.Source}); {visible} visible");

                    if (!knownAbsorbed && run.KnownTask is { IsCompleted: true } knownTask)
                    {
                        AbsorbKnown(run, knownTask);
                        knownAbsorbed = true;
                    }

                    if (clock.Elapsed.TotalSeconds - lastCallEnd < _seams.NameFindIntervalSeconds) continue;

                    List<LivePiece> batch;
                    IReadOnlyList<KnownName> known;
                    List<string> shown, heardOnce;
                    int end;
                    lock (_lock)
                    {
                        var rec = run.Rec;
                        // A failed call leaves the cursor where it was, so its pieces go again with
                        // the next call - capped to the newest MaxBatchPieces so a long outage cannot
                        // grow one call without bound.
                        batch = rec.Pieces.Skip(cursor).Where(p => p.Text.Trim().Length > 0).ToList();
                        if (batch.Count > MaxBatchPieces) batch = batch.Skip(batch.Count - MaxBatchPieces).ToList();
                        end = rec.Pieces.Count;
                        known = rec.Known ?? (IReadOnlyList<KnownName>)Array.Empty<KnownName>();
                        shown = rec.Rules.ShownNames.ToList();
                        heardOnce = rec.Rules.UnconfirmedNames.ToList();
                    }
                    if (batch.Count == 0)
                    {
                        cursor = end;
                        continue;
                    }

                    if (await FindNamesAsync(run, batch, known, shown, heardOnce, ct)) cursor = end;
                    lastCallEnd = clock.Elapsed.TotalSeconds;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Switched off, or the recording stopped.
            }
            catch (Exception ex)
            {
                Fail(run, "name finding: " + ex.Message, ex);
            }
            finally
            {
                // A look-up still running when the loop ends is observed, so its failure is logged
                // rather than left as an unobserved task exception.
                if (!knownAbsorbed && run.KnownTask is { } pending)
                    _ = pending.ContinueWith(t => Log.Warn($"[LiveNames] earlier-meetings look-up ended after the run: {t.Exception!.GetBaseException().Message}"),
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }

        /// <summary>The most pieces one name-finding call carries (about 10 minutes of speech).</summary>
        private const int MaxBatchPieces = 120;

        /// <summary>One name-finding call; false when it failed (its pieces are then sent again).</summary>
        private async Task<bool> FindNamesAsync(Run run, List<LivePiece> batch, IReadOnlyList<KnownName> known,
            List<string> shown, List<string> heardOnce, CancellationToken ct)
        {
            Log.Info($"[LiveNames] FindNamesAsync: {batch.Count} piece(s), {known.Count} known, {shown.Count} shown");
            List<FoundName> found;
            try
            {
                string body = await _seams.Chat(
                    NameFinder.BuildRequestBody(batch, known, shown, heardOnce, DevThrottleClient.ChatModel), ct);
                found = NameFinder.ParseResponse(body, batch.Select(p => p.Id).ToList());
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // A failed call is reported and the next one is made on schedule, carrying this batch
                // again (the caller does not advance past it). Nothing is invented to fill the gap.
                string line = "Name finding failed: " + OneLine(ex.Message);
                Log.Error("[LiveNames] FindNamesAsync FAILED", ex);
                lock (_lock)
                {
                    run.Rec.FinderError = line;
                    run.Rec.AddError(line);
                    run.Rec.Version++;
                }
                return false;
            }

            lock (_lock)
            {
                var rec = run.Rec;
                var byId = batch.ToDictionary(p => p.Id);
                foreach (var f in found)
                {
                    var k = known.FirstOrDefault(x => NameCardRules.Key(x.Name) == NameCardRules.Key(f.Name));
                    double firstHeard = f.Pieces.Min(id => byId[id].Start);
                    rec.Rules.Offer(f.Name, f.About, f.Pieces, firstHeard, k);
                }
                rec.FinderError = null;
                rec.Version++;
            }
            Log.Info($"[LiveNames] FindNamesAsync: {found.Count} candidate(s)");
            return true;
        }

        private async Task<IReadOnlyList<KnownName>> LoadKnownAsync(string dir, CancellationToken ct)
        {
            Log.Info($"[LiveNames] LoadKnownAsync: current={dir}");
            var earlier = await Task.Run(() => _seams.EarlierTranscripts(dir, _seams.UtcNow()), ct);
            if (earlier.Count == 0)
            {
                Log.Info("[LiveNames] LoadKnownAsync: no earlier transcripts in the window - no known names");
                return Array.Empty<KnownName>();
            }
            string body = await _seams.Chat(KnownNamesSource.BuildRequestBody(earlier, DevThrottleClient.ChatModel), ct);
            var names = KnownNamesSource.ParseResponse(body, earlier);
            Log.Info($"[LiveNames] LoadKnownAsync: {names.Count} known name(s) from {earlier.Count} earlier recording(s)");
            return names;
        }

        private void AbsorbKnown(Run run, Task<IReadOnlyList<KnownName>> task)
        {
            lock (_lock)
            {
                if (task.IsCompletedSuccessfully)
                {
                    run.Rec.Known = task.Result;
                }
                else if (!task.IsCanceled)
                {
                    var ex = task.Exception!.GetBaseException();
                    string line = "Earlier meetings not used: " + OneLine(ex.Message);
                    Log.Error("[LiveNames] LoadKnownAsync FAILED", ex);
                    run.Rec.KnownError = line;
                    run.Rec.AddError(line);
                }
                run.Rec.Version++;
            }
        }

        // ---- state changes --------------------------------------------------------------------

        private void SetState(Run run, string state)
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_run, run)) return;   // switched off meanwhile
                run.Rec.State = state;
                run.Rec.Version++;
            }
            Log.Info($"[LiveNames] state -> {state}");
        }

        internal const string NotSignedIn = "Not signed in to DevThrottle - live names need it to find names. Sign in from the tray menu.";

        private void Fail(Run run, string message, Exception? ex)
        {
            string line = OneLine(message);
            bool current;
            lock (_lock)
            {
                current = ReferenceEquals(_run, run);
                if (current)
                {
                    _run = null;
                    run.Reason = "failed";
                    run.Rec.State = LiveNamesState.Failed;
                    run.Rec.FailError = line;
                    run.Rec.AddError(line);
                    run.Rec.Version++;
                }
            }
            if (current && ex != null) Log.Error($"[LiveNames] FAILED: {line}", ex);
            else if (current) Log.Warn($"[LiveNames] FAILED: {line}");
            run.Cts.Cancel();
        }

        private void OnRunEnded(Run run)
        {
            lock (_lock)
            {
                var rec = run.Rec;
                run.Session.OffAtSeconds = Math.Round(rec.Elapsed(), 1);
                run.Session.EndReason = run.Reason;
                run.Session.DroppedPieces = run.Dropped;
                if (_run == null && rec.State == LiveNamesState.Stopping)
                    rec.State = LiveNamesState.Off;
                rec.Version++;
            }
            Log.Info($"[LiveNames] stopped ({run.Reason}): session {run.Session.Index}, dropped pieces={run.Dropped}");
            run.Ended.TrySetResult();
        }

        private static string OneLine(string s)
        {
            string line = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return line.Length <= 160 ? line : line[..160] + "...";
        }

        // ---- per-recording and per-run state --------------------------------------------------

        private sealed class RecordingState
        {
            public RecordingState(string dir, Func<double> elapsed, bool audioTapped)
            {
                Dir = dir;
                Elapsed = elapsed;
                AudioTapped = audioTapped;
                Rules = new NameCardRules(elapsed);
            }

            public string Dir { get; }
            public bool AudioTapped { get; }
            public Func<double> Elapsed { get; }
            public NameCardRules Rules { get; }
            public List<LivePiece> Pieces { get; } = new();
            public List<LiveNamesLog.Session> Sessions { get; } = new();
            public List<LiveNamesLog.ErrorEntry> Errors { get; } = new();
            public IReadOnlyList<KnownName>? Known { get; set; }
            public Run? LastRun { get; set; }
            public string State { get; set; } = LiveNamesState.Off;
            public string? FailError { get; set; }
            public string? FinderError { get; set; }
            public string? KnownError { get; set; }
            public double? LagSeconds { get; set; }
            public int NextPieceId { get; set; } = 1;
            public bool EverOn { get; set; }
            public int Version { get; set; }

            public void AddError(string message) =>
                Errors.Add(new LiveNamesLog.ErrorEntry { AtSeconds = Math.Round(Elapsed(), 1), Message = message });

            public LiveNamesLog ToLog() => LiveNamesLog.From(Known, Pieces, Rules, Sessions, Errors);
        }

        private sealed class Run
        {
            public Run(RecordingState rec, int firstPieceIndex)
            {
                Rec = rec;
                FirstPieceIndex = firstPieceIndex;
                Session = new LiveNamesLog.Session { Index = rec.Sessions.Count + 1 };
                Queue = Channel.CreateBounded<QueuedPiece>(
                    new BoundedChannelOptions(LiveNamesSettings.MaxQueuedPieces)
                    {
                        FullMode = BoundedChannelFullMode.DropOldest,
                        SingleReader = true,
                    },
                    _ => Interlocked.Increment(ref _dropped));
            }

            private int _dropped;
            public int Dropped => Volatile.Read(ref _dropped);

            public RecordingState Rec { get; }
            public int FirstPieceIndex { get; }
            public LiveNamesLog.Session Session { get; }
            public CancellationTokenSource Cts { get; } = new();
            public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Channel<QueuedPiece> Queue { get; }
            public string Reason { get; set; } = "";
            public volatile Task<IReadOnlyList<KnownName>>? KnownTask;

            private readonly StreamTap _you = new();
            private readonly StreamTap _them = new();

            /// <summary>Capture thread. Each stream has its own tap and is only ever fed by its own
            /// capture thread, so a tap needs no lock.</summary>
            public void Push(LiveStream stream, PcmShape shape, byte[] buffer, int count)
            {
                var tap = stream == LiveStream.You ? _you : _them;
                if (tap.Converter == null)
                {
                    tap.Converter = new PcmTo16kMono(shape);
                    tap.StartRecordingSeconds = Rec.Elapsed();
                    Log.Info($"[LiveNames] tap {stream}: first buffer, {shape}, at {tap.StartRecordingSeconds:F1}s");
                }
                float[] samples = tap.Converter.Convert(buffer, count);
                foreach (var piece in tap.Cutter.Push(samples))
                {
                    Queue.Writer.TryWrite(new QueuedPiece(stream, piece,
                        tap.StartRecordingSeconds + piece.StartSeconds, Stopwatch.GetTimestamp()));
                }
            }
        }

        private sealed class StreamTap
        {
            public PcmTo16kMono? Converter { get; set; }
            public VadPieceCutter Cutter { get; } = new();
            public double StartRecordingSeconds { get; set; }
        }

        private sealed record QueuedPiece(LiveStream Stream, VadPiece Piece, double RecordingStart, long CutTimestamp);
    }
}

namespace AgentEyes.LiveNames
{
    /// <summary>The words the HUD shows for the live-names state. Pure, so it is unit-tested.</summary>
    internal static class LiveNamesText
    {
        /// <summary>The panel's status line: "Listening", plus the current lag in seconds.</summary>
        public static string StatusLine(string state, double? lagSeconds) => state switch
        {
            LiveNamesState.Starting => "Starting...",
            LiveNamesState.Downloading => "Downloading speech model...",
            LiveNamesState.Loading => "Loading speech model...",
            LiveNamesState.Listening => lagSeconds is double lag
                ? "Listening - " + lag.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s behind"
                : "Listening",
            LiveNamesState.Stopping => "Stopping...",
            LiveNamesState.Failed => "Stopped",
            LiveNamesState.Off => "Off",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "unknown live-names state"),
        };
    }
}
