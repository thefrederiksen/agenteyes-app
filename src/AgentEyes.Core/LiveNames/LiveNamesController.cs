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

        /// <summary>The most pieces one name-finding call carries. <see cref="LiveNamesSettings.MaxBatchPieces"/> in production.</summary>
        public int MaxBatchPieces { get; init; } = LiveNamesSettings.MaxBatchPieces;

        /// <summary>How long a stopped run may spend transcribing the pieces it already holds. <see cref="LiveNamesSettings.StopDrainTimeout"/> in production.</summary>
        public TimeSpan StopDrainTimeout { get; init; } = LiveNamesSettings.StopDrainTimeout;

        /// <summary>The same, when the RECORDING stops (its stop waits on it). <see cref="LiveNamesSettings.RecordingStopDrainTimeout"/> in production.</summary>
        public TimeSpan RecordingStopDrainTimeout { get; init; } = LiveNamesSettings.RecordingStopDrainTimeout;

        /// <summary>How long the recording's stop waits for its runs to end. <see cref="LiveNamesSettings.WorkerStopTimeout"/> in production.</summary>
        public TimeSpan StopWait { get; init; } = LiveNamesSettings.WorkerStopTimeout;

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
    ///  - ONE finder loop makes every chat call of the run, one at a time: FIRST the earlier-meetings
    ///    (known names) look-up, and only once that has completed or failed, a name-finding call about
    ///    every 30 s of new text. Calls never overlap, a slow call delays the next. Text sent while the
    ///    known names were missing (the look-up failed) is sent again once a later run has them;
    ///  - ONE card ticker shows queued cards on a steady tick, so a card due during a slow chat call
    ///    is not held back by it.
    ///
    /// STOPPING (switch-off, stop, discard): audio stops being taken, the piece in progress on each
    /// stream is flushed, a chat call in flight is cancelled, and the worker transcribes what it
    /// already holds (bounded by <see cref="LiveNamesSettings.StopDrainTimeout"/>, or the shorter
    /// <see cref="LiveNamesSettings.RecordingStopDrainTimeout"/> when the recording stops). live-names.json
    /// is written only when every run of the recording has really ended within the stop's wait; a run
    /// still going then means no file, and an error in the log, never a file written early.
    ///
    /// ONE FINDER AT A TIME per recording (<c>FinderGate</c>): a switch-off and straight back on cannot
    /// put two runs' chat calls in flight together, and the next run classifies from where the last
    /// one stopped (<c>FindCursor</c>), so text heard at the end of the previous run is not skipped.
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
        /// The recording is ending (stop or discard): stop the run, wait (bounded) for every run of
        /// this recording to end, and write live-names.json when the feature was on at any point.
        /// Returns the file written, or null when none was: never switched on, or a run still had not
        /// ended when the wait ran out (logged as an error - a file then would miss that run's end and
        /// its last pieces, and a later one would land in a folder already handed back).
        /// Blocks for at most <see cref="LiveNamesSeams.StopWait"/>; never call it on the UI thread.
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

            run?.BeginStop(_seams.RecordingStopDrainTimeout);

            // EVERY run of the recording, not only the running one: a run switched off (or failed) a
            // moment before the stop may still be draining, and its session must be closed and its
            // last pieces in before the log is written.
            Task[] pending;
            lock (_lock) pending = rec.Runs.Select(r => (Task)r.Ended.Task).Where(t => !t.IsCompleted).ToArray();
            bool ended = pending.Length == 0 || Task.WaitAll(pending, _seams.StopWait);

            lock (_lock)
            {
                if (ReferenceEquals(_rec, rec)) _rec = null;
            }

            if (!rec.EverOn)
            {
                Log.Info("[LiveNames] EndRecording: done, log not written - never switched on");
                return null;
            }
            if (!ended)
            {
                // Not written: a file now would miss that run's end and its last pieces, and a file
                // written later would land in a folder the recorder has already handed to the
                // post-recording passes (or deleted, on a discard). Said loudly instead.
                Log.Error($"[LiveNames] EndRecording: {pending.Count(t => !t.IsCompleted)} run(s) still had not ended after {_seams.StopWait.TotalSeconds:F0}s - live-names.json NOT written for {rec.Dir}");
                return null;
            }

            string written = WriteLog(rec);
            Log.Info($"[LiveNames] EndRecording: done, log={written}");
            return written;
        }

        /// <summary>Snapshot the recording's trial log and write it. The snapshot is taken under the
        /// lock; the write is OUTSIDE it, because the HUD reads Snapshot() on its UI thread under it.</summary>
        private string WriteLog(RecordingState rec)
        {
            LiveNamesLog log;
            lock (_lock) log = rec.ToLog();
            string path = Path.Combine(rec.Dir, LiveNamesSettings.LogFileName);
            LiveNamesLog.Write(path, log);
            return path;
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
                run = new Run(rec);
                rec.State = LiveNamesState.Starting;
                rec.FailError = null;
                rec.FinderError = null;
                rec.KnownError = null;
                rec.Sessions.Add(run.Session);
                run.Session.OnAtSeconds = Math.Round(rec.Elapsed(), 1);
                rec.Version++;
                rec.Runs.Add(run);
                _run = run;
            }

            Log.Info($"[LiveNames] TurnOn: starting (session {run.Session.Index}) at {run.Session.OnAtSeconds:F1}s");
            Task.Run(() => RunAsync(run)).ContinueWith(_ => OnRunEnded(run), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
            return Snapshot();
        }

        /// <summary>Switch live names off. Returns at once; the run drains and ends in the background.</summary>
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
            run.BeginStop(_seams.StopDrainTimeout);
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
            if (run == null || run.Stop.IsCancellationRequested) return;
            try
            {
                run.Push(stream, shape, buffer, count);
            }
            catch (Exception ex)
            {
                Fail(run, $"audio tap ({stream}): {ex.Message}", ex);
            }
        }

        // ---- the run --------------------------------------------------------------------------

        /// <summary>One run, from the switch-on to its end. Every part catches its own failures.</summary>
        private async Task RunAsync(Run run)
        {
            // Checked here, not in TurnOn: reading the stored credential is disk + DPAPI work, and
            // TurnOn runs on the HUD's UI thread. Checked BEFORE any part starts, so no chat call is
            // ever made without an account.
            bool signedIn;
            try
            {
                signedIn = _seams.SignedIn();
            }
            catch (Exception ex)
            {
                Fail(run, "sign-in check: " + ex.Message, ex);
                return;
            }
            if (!signedIn)
            {
                Fail(run, NotSignedIn, null);
                return;
            }
            await Task.WhenAll(
                Task.Run(() => WorkerAsync(run)),
                Task.Run(() => FinderLoopAsync(run)),
                Task.Run(() => CardTickLoopAsync(run)));
        }

        // ---- the worker -----------------------------------------------------------------------

        private async Task WorkerAsync(Run run)
        {
            var stop = run.Stop.Token;
            var abort = run.Abort.Token;
            ILiveSpeechToText? stt = null;
            try
            {
                // A model still loading when the run is stopped is not worth finishing.
                stt = await _seams.LoadSpeechToText(s => SetState(run, s), stop);
                SetState(run, LiveNamesState.Listening);
                Log.Info("[LiveNames] Worker: listening");

                // The queue is completed at the stop (after the in-progress pieces are flushed into
                // it), so this loop ends by itself once the run's last piece is transcribed. Only the
                // drain deadline or a failure cuts it short.
                await foreach (var q in run.Queue.Reader.ReadAllAsync(abort))
                {
                    string text = await stt.TranscribeAsync(q.Piece.Samples, abort);
                    abort.ThrowIfCancellationRequested();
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
                Log.Info("[LiveNames] Worker: every queued piece transcribed");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested || abort.IsCancellationRequested)
            {
                // Switched off or stopped before the model loaded, or the drain deadline (or a
                // failure) cut the run short. OnRunEnded logs the stop.
                if (stt == null)
                    Log.Warn($"[LiveNames] Worker: stopped while the model was loading - {run.Queue.Reader.Count} queued piece(s) not transcribed");
                else if (abort.IsCancellationRequested && run.Reason != "failed")
                    Log.Warn($"[LiveNames] Worker: stopped before every queued piece was transcribed ({run.Queue.Reader.Count} left)");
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

        // ---- the finder: every chat call of the run, one at a time -----------------------------

        private async Task FinderLoopAsync(Run run)
        {
            var ct = run.Stop.Token;
            var clock = Stopwatch.StartNew();
            double lastCallEnd = 0;
            bool backlog = false;
            bool gated = false;

            try
            {
                // One finder per recording at a time: a previous run's call is cancelled at its stop,
                // so this wait is short, and it is what keeps two runs' calls from overlapping.
                await run.Rec.FinderGate.WaitAsync(ct);
                gated = true;

                // No name-finding call before the known-names call has completed or failed: a name
                // classified without that list cannot be matched to an earlier meeting.
                await EnsureKnownNamesAsync(run, ct);

                while (true)
                {
                    await Task.Delay(_seams.Tick, ct);
                    if (!backlog && clock.Elapsed.TotalSeconds - lastCallEnd < _seams.NameFindIntervalSeconds) continue;

                    FindBatch batch;
                    lock (_lock)
                    {
                        batch = TakeBatchLocked(run.Rec);
                        if (batch.Pieces.Count == 0) run.Rec.FindCursor = batch.NewCursor;
                    }
                    if (batch.Pieces.Count == 0)
                    {
                        backlog = false;
                        continue;
                    }

                    bool ok = await FindNamesAsync(run, batch.Pieces, batch.Known, batch.Shown, batch.HeardOnce, ct);
                    if (ok)
                    {
                        lock (_lock) CommitBatchLocked(run.Rec, batch);
                    }
                    // A failed call leaves everything where it was, so its pieces go again with the
                    // next call on schedule. A successful call with more waiting goes straight on.
                    backlog = ok && batch.More;
                    lastCallEnd = clock.Elapsed.TotalSeconds;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Switched off, or the recording stopped: the call in flight is cancelled.
            }
            catch (Exception ex)
            {
                Fail(run, "name finding: " + ex.Message, ex);
            }
            finally
            {
                if (gated) run.Rec.FinderGate.Release();
            }
        }

        /// <summary>The pieces one name-finding call carries, and what to move on success.</summary>
        private sealed class FindBatch
        {
            public List<LivePiece> Pieces { get; } = new();
            public IReadOnlyList<KnownName> Known { get; init; } = Array.Empty<KnownName>();
            public bool KnownMissing { get; init; }
            public List<string> Shown { get; init; } = new();
            public List<string> HeardOnce { get; init; } = new();
            public int Resent { get; set; }
            public List<LivePiece> New { get; } = new();
            public int NewCursor { get; set; }
            public bool More { get; set; }
        }

        /// <summary>
        /// The next name-finding batch, OLDEST FIRST, capped at <see cref="LiveNamesSeams.MaxBatchPieces"/>:
        /// first the pieces sent earlier without the known names (only once the recording has them),
        /// then the pieces not yet classified, from the recording's <c>FindCursor</c>. A longer backlog is left for the
        /// next call (<see cref="FindBatch.More"/>), never skipped.
        /// </summary>
        private FindBatch TakeBatchLocked(RecordingState rec)
        {
            int max = _seams.MaxBatchPieces;
            var batch = new FindBatch
            {
                Known = rec.Known ?? (IReadOnlyList<KnownName>)Array.Empty<KnownName>(),
                KnownMissing = rec.Known == null,
                Shown = rec.Rules.ShownNames.ToList(),
                HeardOnce = rec.Rules.UnconfirmedNames.ToList(),
            };
            if (rec.Known != null)
            {
                foreach (var p in rec.SentWithoutKnown)
                {
                    if (batch.Pieces.Count >= max) { batch.More = true; break; }
                    batch.Pieces.Add(p);
                    batch.Resent++;
                }
            }

            int i = rec.FindCursor;
            for (; i < rec.Pieces.Count; i++)
            {
                var p = rec.Pieces[i];
                if (p.Text.Trim().Length == 0) continue;
                if (batch.Pieces.Count >= max) { batch.More = true; break; }
                batch.Pieces.Add(p);
                batch.New.Add(p);
            }
            batch.NewCursor = i;
            return batch;
        }

        /// <summary>A batch was classified: move past it, and remember what went without the known names.</summary>
        private static void CommitBatchLocked(RecordingState rec, FindBatch batch)
        {
            if (batch.Resent > 0)
            {
                rec.SentWithoutKnown.RemoveRange(0, batch.Resent);
                Log.Info($"[LiveNames] {batch.Resent} piece(s) sent again now that the known names exist");
            }
            if (batch.KnownMissing) rec.SentWithoutKnown.AddRange(batch.New);
            rec.FindCursor = batch.NewCursor;
        }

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

        /// <summary>
        /// The earlier-meetings look-up, made ONCE per recording (a later run makes it again only if it
        /// has not succeeded yet). Returns when it has completed or failed; a failure is one line in
        /// the panel, and the run goes on finding names without the list.
        /// </summary>
        private async Task EnsureKnownNamesAsync(Run run, CancellationToken ct)
        {
            var rec = run.Rec;
            lock (_lock)
            {
                if (rec.Known != null)
                {
                    Log.Info($"[LiveNames] EnsureKnownNamesAsync: already have {rec.Known.Count} known name(s)");
                    return;
                }
            }
            Log.Info($"[LiveNames] EnsureKnownNamesAsync: current={rec.Dir}");
            try
            {
                var earlier = await Task.Run(() => _seams.EarlierTranscripts(rec.Dir, _seams.UtcNow()), ct);
                IReadOnlyList<KnownName> names = Array.Empty<KnownName>();
                if (earlier.Count == 0)
                {
                    Log.Info("[LiveNames] EnsureKnownNamesAsync: no earlier transcripts in the window - no known names");
                }
                else
                {
                    string body = await _seams.Chat(KnownNamesSource.BuildRequestBody(earlier, DevThrottleClient.ChatModel), ct);
                    names = KnownNamesSource.ParseResponse(body, earlier);
                    Log.Info($"[LiveNames] EnsureKnownNamesAsync: {names.Count} known name(s) from {earlier.Count} earlier recording(s)");
                }
                lock (_lock)
                {
                    rec.Known = names;
                    rec.KnownError = null;
                    rec.Version++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                string line = "Earlier meetings not used: " + OneLine(ex.Message);
                Log.Error("[LiveNames] EnsureKnownNamesAsync FAILED", ex);
                lock (_lock)
                {
                    rec.KnownError = line;
                    rec.AddError(line);
                    rec.Version++;
                }
            }
        }

        // ---- the card ticker ------------------------------------------------------------------

        /// <summary>Shows queued cards on a steady tick, independent of any chat call in flight.</summary>
        private async Task CardTickLoopAsync(Run run)
        {
            var ct = run.Stop.Token;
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
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Switched off, or the recording stopped.
            }
            catch (Exception ex)
            {
                Fail(run, "cards: " + ex.Message, ex);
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
                else
                {
                    // Already switched off or stopped, and failing while it drains: recorded in the
                    // trial log, not shown as the panel's state.
                    run.Rec.AddError(line);
                }
            }
            if (ex != null) Log.Error($"[LiveNames] FAILED{(current ? "" : " (while stopping)")}: {line}", ex);
            else Log.Warn($"[LiveNames] FAILED{(current ? "" : " (while stopping)")}: {line}");
            run.BeginStop(_seams.StopDrainTimeout);
            run.Abort.Cancel();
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
            // Every part has ended and the run is no longer current (a stop or a failure cleared it
            // before anything could end), so nothing cancels these again; disposing also drops the
            // drain timer.
            run.Stop.Dispose();
            run.Abort.Dispose();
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

            /// <summary>Pieces classified while the known names were missing (the look-up failed),
            /// oldest first: sent again once the recording has the list.</summary>
            public List<LivePiece> SentWithoutKnown { get; } = new();

            /// <summary>The first piece not yet classified for names, across runs.</summary>
            public int FindCursor { get; set; }

            /// <summary>Held by the one finder making chat calls for this recording.</summary>
            public SemaphoreSlim FinderGate { get; } = new(1, 1);

            /// <summary>Every run of this recording, in order; the stop waits for all of them.</summary>
            public List<Run> Runs { get; } = new();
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
            public Run(RecordingState rec)
            {
                Rec = rec;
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
            private int _stopping;
            public int Dropped => Volatile.Read(ref _dropped);

            public RecordingState Rec { get; }
            public LiveNamesLog.Session Session { get; }

            /// <summary>The run is stopping: take no more audio, cancel the chat call in flight, stop
            /// the card ticker. The worker still transcribes what it holds.</summary>
            public CancellationTokenSource Stop { get; } = new();

            /// <summary>The run is cut short: a failure, or the drain deadline after a stop.</summary>
            public CancellationTokenSource Abort { get; } = new();

            public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Channel<QueuedPiece> Queue { get; }
            public string Reason { get; set; } = "";

            private readonly StreamTap _you = new(LiveStream.You);
            private readonly StreamTap _them = new(LiveStream.Them);

            /// <summary>
            /// Capture thread. Each stream has its own tap and is only ever fed by its own capture
            /// thread; the tap's lock is uncontended except for the one moment the stop flushes it.
            /// </summary>
            public void Push(LiveStream stream, PcmShape shape, byte[] buffer, int count)
            {
                var tap = stream == LiveStream.You ? _you : _them;
                lock (tap)
                {
                    if (tap.Closed) return;
                    if (tap.Converter == null)
                    {
                        tap.Converter = new PcmTo16kMono(shape);
                        tap.StartRecordingSeconds = Rec.Elapsed();
                        Log.Info($"[LiveNames] tap {stream}: first buffer, {shape}, at {tap.StartRecordingSeconds:F1}s");
                    }
                    float[] samples = tap.Converter.Convert(buffer, count);
                    foreach (var piece in tap.Cutter.Push(samples)) Enqueue(tap, piece);
                }
            }

            /// <summary>
            /// Begin the stop, once: close both taps (flushing the piece each had in progress into the
            /// queue), complete the queue so the worker ends when it has transcribed it, cancel the
            /// chat call and the ticker, and arm the drain deadline.
            /// </summary>
            public void BeginStop(TimeSpan drainTimeout)
            {
                if (Interlocked.Exchange(ref _stopping, 1) == 1) return;
                Stop.Cancel();
                try
                {
                    foreach (var tap in new[] { _you, _them }) CloseTap(tap);
                }
                finally
                {
                    // Always: the worker ends only once the queue is complete, and the deadline is
                    // what bounds it.
                    Queue.Writer.TryComplete();
                    Abort.CancelAfter(drainTimeout);
                }
            }

            /// <summary>
            /// Close one tap and flush its piece in progress. BeginStop runs on the failure path of the
            /// capture callback too, where the cutter that just threw may be broken: a flush failure is
            /// therefore caught HERE, logged, and costs only that piece - it must never escape into
            /// the capture thread or keep the other tap from closing.
            /// </summary>
            private void CloseTap(StreamTap tap)
            {
                lock (tap)
                {
                    tap.Closed = true;
                    if (tap.Converter == null) return;
                    try
                    {
                        var piece = tap.Cutter.Flush();
                        if (piece == null) return;
                        Log.Info($"[LiveNames] tap {tap.Stream}: flushed the piece in progress ({piece.DurationSeconds:F1}s)");
                        Enqueue(tap, piece);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[LiveNames] tap {tap.Stream}: flushing the piece in progress FAILED - that piece is lost", ex);
                    }
                }
            }

            private void Enqueue(StreamTap tap, VadPiece piece) =>
                Queue.Writer.TryWrite(new QueuedPiece(tap.Stream, piece,
                    tap.StartRecordingSeconds + piece.StartSeconds, Stopwatch.GetTimestamp()));
        }

        private sealed class StreamTap
        {
            public StreamTap(LiveStream stream) { Stream = stream; }
            public LiveStream Stream { get; }
            public PcmTo16kMono? Converter { get; set; }
            public VadPieceCutter Cutter { get; } = new();
            public double StartRecordingSeconds { get; set; }
            public bool Closed { get; set; }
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
