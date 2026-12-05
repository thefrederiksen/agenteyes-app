using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AgentEyes.LiveNames;
using Xunit;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Issue #270: the live-names controller end to end, with the speech model and the chat endpoint
    /// replaced by fakes - the audio tap, the worker, the name-finding loop, the card rules, the
    /// switch, and the trial log written at the stop. Nothing here loads Whisper or reaches a network.
    /// </summary>
    public sealed class LiveNamesControllerTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "agenteyes-livenames-tests", Guid.NewGuid().ToString("N"));
        private double _clock;

        public LiveNamesControllerTests()
        {
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private string LogPath => Path.Combine(_dir, LiveNamesSettings.LogFileName);

        /// <summary>Fake speech-to-text: every piece "says" the next line of its script.</summary>
        private sealed class ScriptedSpeech : ILiveSpeechToText
        {
            private readonly Queue<string> _lines;
            public ScriptedSpeech(params string[] lines) { _lines = new Queue<string>(lines); }
            public int Disposed;
            public int Calls;
            public Task<string> TranscribeAsync(float[] samples, CancellationToken ct)
            {
                Interlocked.Increment(ref Calls);
                return Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : "");
            }
            public void Dispose() => Interlocked.Increment(ref Disposed);
        }

        /// <summary>
        /// Fake chat: the known-names call answers Contoso from an earlier meeting; every name-finding
        /// call names Acme in every line it was sent, plus Contoso where a line mentions it.
        /// </summary>
        private static Task<string> Chat(string payload, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(payload);
            string system = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
            string user = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            if (system.Contains("earlier meeting transcripts"))
                return Task.FromResult(LiveNamesTestChat.Answer("{\"names\":[{\"name\":\"Contoso\",\"about\":\"a customer\",\"meeting\":1}]}"));

            var lines = Regex.Matches(user, @"^\[(\d+)\] \w+: (.*)$", RegexOptions.Multiline)
                .Select(m => (Id: int.Parse(m.Groups[1].Value), Text: m.Groups[2].Value)).ToList();
            var names = new List<object>
            {
                new { name = "Acme", about = "a supplier", kind = "company", lines = lines.Where(l => l.Text.Contains("Acme")).Select(l => l.Id).ToArray() },
                new { name = "Contoso", about = "", kind = "company", lines = lines.Where(l => l.Text.Contains("Contoso")).Select(l => l.Id).ToArray() },
            };
            return Task.FromResult(LiveNamesTestChat.Answer(JsonSerializer.Serialize(new { names })));
        }

        private LiveNamesController NewController(ILiveSpeechToText speech, bool signedIn = true,
            Func<Action<string>, CancellationToken, Task<ILiveSpeechToText>>? load = null) =>
            new(new LiveNamesSeams
            {
                LoadSpeechToText = load ?? ((onState, ct) => Task.FromResult(speech)),
                Chat = Chat,
                EarlierTranscripts = (current, now) => new List<EarlierTranscript>
                {
                    new() { Recording = new EarlierRecording { Dir = "earlier", StartedUtc = now.AddHours(-2) }, Text = "we met Contoso" },
                },
                SignedIn = () => signedIn,
                UtcNow = () => DateTime.UtcNow,
                Tick = TimeSpan.FromMilliseconds(10),
                NameFindIntervalSeconds = 0.02,
            });

        /// <summary>One second of 220 Hz at half scale then 0.7 s of silence, as 48 kHz 16-bit mic buffers.</summary>
        private static void SpeakOnePiece(LiveNamesController c)
        {
            var shape = new PcmShape(48000, 1, 16, IsFloat: false);
            for (int b = 0; b < 34; b++)   // 34 x 50 ms = 1.7 s
            {
                var buf = new byte[4800];
                for (int i = 0; i < 2400; i++)
                {
                    int n = b * 2400 + i;
                    short s = n < 48000 ? (short)(16000 * Math.Sin(2 * Math.PI * 220 * n / 48000.0)) : (short)0;
                    buf[2 * i] = (byte)(s & 0xFF);
                    buf[2 * i + 1] = (byte)((s >> 8) & 0xFF);
                }
                c.OnAudio(LiveStream.You, shape, buf, buf.Length);
            }
        }

        /// <summary>One second of 220 Hz with NO pause after it: the piece is still in progress.</summary>
        private static void SpeakWithoutPausing(LiveNamesController c)
        {
            var shape = new PcmShape(48000, 1, 16, IsFloat: false);
            for (int b = 0; b < 20; b++)   // 20 x 50 ms = 1.0 s
            {
                var buf = new byte[4800];
                for (int i = 0; i < 2400; i++)
                {
                    int n = b * 2400 + i;
                    short s = (short)(16000 * Math.Sin(2 * Math.PI * 220 * n / 48000.0));
                    buf[2 * i] = (byte)(s & 0xFF);
                    buf[2 * i + 1] = (byte)((s >> 8) & 0xFF);
                }
                c.OnAudio(LiveStream.You, shape, buf, buf.Length);
            }
        }

        private static bool IsKnownNamesCall(string payload) => payload.Contains("earlier meeting transcripts");

        /// <summary>The piece ids a name-finding payload carries.</summary>
        private static List<int> PieceIds(string payload)
        {
            using var doc = JsonDocument.Parse(payload);
            string user = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            return Regex.Matches(user, @"^\[(\d+)\] ", RegexOptions.Multiline).Select(m => int.Parse(m.Groups[1].Value)).ToList();
        }

        private static void WaitFor(Func<bool> condition, string what)
        {
            Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), "timed out waiting for " + what);
        }

        [Fact]
        public void TurnOn_NoRecording_ThrowsNotRecording()
        {
            var c = NewController(new ScriptedSpeech());
            var ex = Assert.Throws<UsageException>(() => c.TurnOn());
            Assert.Contains("not recording", ex.Message);
            Assert.Throws<UsageException>(() => c.TurnOff());
        }

        [Fact]
        public void EndRecording_NeverTurnedOn_WritesNoLog()
        {
            var c = NewController(new ScriptedSpeech());
            c.BeginRecording(_dir, () => _clock, audioTapped: true);

            Assert.Null(c.EndRecording());
            Assert.False(File.Exists(LogPath));
        }

        [Fact]
        public void TurnOn_ThenSpeech_ShowsConfirmedCardsSlowlyAndWritesTheTrialLog()
        {
            var speech = new ScriptedSpeech("we buy from Acme", "Contoso called", "Acme again", "nothing");
            var c = NewController(speech);
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            _clock = 10;

            var first = c.TurnOn();
            Assert.True(first.Enabled);
            Assert.Equal(LiveNamesState.Starting, first.State);
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");

            SpeakOnePiece(c);
            WaitFor(() => c.Snapshot().LagSeconds != null, "the first piece");
            SpeakOnePiece(c);
            SpeakOnePiece(c);

            // Contoso is known from the earlier meeting, so one mention confirms it; Acme needs two
            // pieces. Both confirm, but the clock does not move: only ONE card may appear.
            WaitFor(() => c.Snapshot().Cards.Count == 1, "the first card");
            Thread.Sleep(200);
            Assert.Single(c.Snapshot().Cards);

            _clock = 75;   // the next minute
            WaitFor(() => c.Snapshot().Cards.Count == 2, "the second card a minute later");
            var cards = c.Snapshot().Cards;
            Assert.Equal(new[] { "Acme", "Contoso" }.OrderBy(x => x), cards.Select(x => x.Name).OrderBy(x => x));
            Assert.Equal(75, cards[0].ShownAtSeconds);   // newest first
            Assert.Contains(cards, x => x.Source.StartsWith("earlier meeting ") && x.Name == "Contoso");
            Assert.Contains(cards, x => x.Source == "this meeting" && x.Name == "Acme");

            string? written = c.EndRecording();

            Assert.Equal(LogPath, written);
            Assert.Equal(1, speech.Disposed);   // the worker released its model
            using var log = JsonDocument.Parse(File.ReadAllText(LogPath));
            var root = log.RootElement;
            Assert.Equal(3, root.GetProperty("pieces").GetArrayLength());
            var piece = root.GetProperty("pieces")[0];
            Assert.Equal("you", piece.GetProperty("stream").GetString());
            Assert.Equal("we buy from Acme", piece.GetProperty("text").GetString());
            Assert.True(piece.GetProperty("end").GetDouble() > piece.GetProperty("start").GetDouble());
            Assert.True(piece.GetProperty("lag").GetDouble() >= 0);
            var acme = root.GetProperty("candidates").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "Acme");
            Assert.True(acme.GetProperty("shown").GetBoolean());
            Assert.Equal(2, acme.GetProperty("pieces").GetArrayLength());
            Assert.True(acme.TryGetProperty("firstHeardSeconds", out _));
            Assert.Equal(2, root.GetProperty("cards").GetArrayLength());
            Assert.Equal("recording stopped", root.GetProperty("sessions")[0].GetProperty("endReason").GetString());
            Assert.Equal("Contoso", root.GetProperty("knownNames")[0].GetProperty("name").GetString());
        }

        [Fact]
        public void TurnOff_EndsTheWorkerAndKeepsTheRecordingsLog()
        {
            var speech = new ScriptedSpeech();
            var c = NewController(speech);
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");

            var off = c.TurnOff();

            Assert.False(off.Enabled);
            WaitFor(() => c.Snapshot().State == LiveNamesState.Off, "off");
            Assert.Equal(1, speech.Disposed);
            SpeakOnePiece(c);   // audio after the switch-off goes nowhere
            Assert.Equal(LogPath, c.EndRecording());   // it WAS on in this recording
            using var log = JsonDocument.Parse(File.ReadAllText(LogPath));
            Assert.Equal(0, log.RootElement.GetProperty("pieces").GetArrayLength());
            Assert.Equal("turned off", log.RootElement.GetProperty("sessions")[0].GetProperty("endReason").GetString());
        }

        [Fact]
        public void TurnOn_NotSignedIn_FailsWithAOneLineError()
        {
            var c = NewController(new ScriptedSpeech(), signedIn: false);
            c.BeginRecording(_dir, () => _clock, audioTapped: true);

            c.TurnOn();

            WaitFor(() => c.Snapshot().State == LiveNamesState.Failed, "failed");
            var st = c.Snapshot();
            Assert.False(st.Enabled);
            Assert.Equal(LiveNamesController.NotSignedIn, st.Error);
        }

        [Fact]
        public void TurnOn_ModelLoadFails_ShowsTheErrorAndCanBeRetried()
        {
            int attempts = 0;
            var speech = new ScriptedSpeech();
            var c = NewController(speech, load: (onState, ct) =>
            {
                onState(LiveNamesState.Downloading);
                if (Interlocked.Increment(ref attempts) == 1) throw new UsageException("failed to download Whisper model (BaseEn): offline");
                return Task.FromResult<ILiveSpeechToText>(speech);
            });
            c.BeginRecording(_dir, () => _clock, audioTapped: true);

            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Failed, "failed");
            Assert.Contains("offline", c.Snapshot().Error);

            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening on the retry");
            Assert.Null(c.Snapshot().Error);
            c.EndRecording();
        }

        [Fact]
        public void TurnOn_CameraOnlyRecording_SaysThereIsNothingToHear()
        {
            var c = NewController(new ScriptedSpeech());
            c.BeginRecording(_dir, () => _clock, audioTapped: false);

            var st = c.TurnOn();

            Assert.False(st.Enabled);
            Assert.Equal(LiveNamesState.Failed, st.State);
            Assert.Contains("no live audio", st.Error);
            Assert.Null(c.EndRecording());   // never ran, so no trial log
        }

        [Fact]
        public void FindNames_FailedCall_SendsItsPiecesAgainWithTheNextCall()
        {
            int calls = 0;
            var sent = new List<string>();
            var c = new LiveNamesController(new LiveNamesSeams
            {
                LoadSpeechToText = (s, ct) => Task.FromResult<ILiveSpeechToText>(new ScriptedSpeech("Acme one", "Acme two")),
                Chat = (payload, ct) =>
                {
                    if (payload.Contains("earlier meeting transcripts")) return Chat(payload, ct);
                    lock (sent) sent.Add(payload);
                    if (Interlocked.Increment(ref calls) == 1) throw new DevThrottle.DevThrottleException("timeout", 408);
                    return Chat(payload, ct);
                },
                EarlierTranscripts = (cur, now) => new List<EarlierTranscript>(),
                SignedIn = () => true,
                Tick = TimeSpan.FromMilliseconds(10),
                NameFindIntervalSeconds = 0.3,
            });
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");
            SpeakOnePiece(c);
            // The fake counts the call on entry, before the controller has recorded its failure, so
            // wait for the recorded error itself rather than the count.
            WaitFor(() => c.Snapshot().Error?.StartsWith("Name finding failed") == true, "the failing call's error");
            SpeakOnePiece(c);

            WaitFor(() => c.Snapshot().Cards.Count == 1, "Acme confirmed from both pieces");
            lock (sent) Assert.Contains("Acme one", sent[1]);   // the failed batch went again
            Assert.Null(c.Snapshot().Error);
            c.EndRecording();
        }

        [Fact]
        public void EndRecording_RightAfterTurnOff_WaitsForThatRunBeforeWritingTheLog()
        {
            var release = new ManualResetEventSlim(false);
            var c = NewController(new ScriptedSpeech(), load: async (s, ct) =>
            {
                // A worker still busy when the stop comes: it ignores cancellation for a moment.
                await Task.Run(() => release.Wait(TimeSpan.FromSeconds(5)));
                return new ScriptedSpeech();
            });
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            c.TurnOn();
            c.TurnOff();
            _ = Task.Run(async () => { await Task.Delay(300); release.Set(); });

            c.EndRecording();

            using var log = JsonDocument.Parse(File.ReadAllText(LogPath));
            var session = log.RootElement.GetProperty("sessions")[0];
            Assert.Equal("turned off", session.GetProperty("endReason").GetString());
            Assert.NotEqual(JsonValueKind.Null, session.GetProperty("offAtSeconds").ValueKind);
        }

        // ---- Review Gate round 1 on PR #271 -------------------------------------------------------

        /// <summary>
        /// Blocking defect 1: the known-names call answers long AFTER the first name-finding call
        /// would have run. No name-finding call may start before it has answered, no two chat calls
        /// may be in flight together, and a known name said ONCE must still become a card.
        /// </summary>
        [Fact]
        public void FindNames_KnownNamesAnswerAfterTheFirstFindIsDue_WaitsAndAKnownNameSaidOnceBecomesACard()
        {
            var knownGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int inFlight = 0, maxInFlight = 0, finds = 0;
            int knownAnswered = 0, findsBeforeKnown = 0;
            var speech = new ScriptedSpeech("Contoso called");
            var c = new LiveNamesController(new LiveNamesSeams
            {
                LoadSpeechToText = (s, ct) => Task.FromResult<ILiveSpeechToText>(speech),
                Chat = async (payload, ct) =>
                {
                    int now = Interlocked.Increment(ref inFlight);
                    InterlockedMax(ref maxInFlight, now);
                    try
                    {
                        if (IsKnownNamesCall(payload))
                        {
                            await knownGate.Task.WaitAsync(ct);
                            string answer = await Chat(payload, ct);
                            Volatile.Write(ref knownAnswered, 1);
                            return answer;
                        }
                        if (Volatile.Read(ref knownAnswered) == 0) Interlocked.Increment(ref findsBeforeKnown);
                        Interlocked.Increment(ref finds);
                        return await Chat(payload, ct);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref inFlight);
                    }
                },
                EarlierTranscripts = (cur, now) => new List<EarlierTranscript>
                {
                    new() { Recording = new EarlierRecording { Dir = "earlier", StartedUtc = now.AddHours(-2) }, Text = "we met Contoso" },
                },
                SignedIn = () => true,
                Tick = TimeSpan.FromMilliseconds(10),
                NameFindIntervalSeconds = 0.02,
            });
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");

            SpeakOnePiece(c);
            WaitFor(() => c.Snapshot().LagSeconds != null, "the piece transcribed");
            // Fifteen find intervals: the old code had sent the piece by now. KNOWN LIMIT (6c rule 6):
            // this window is the runner's clock - on a runner too slow to tick the finder inside it,
            // the old code would also show 0 here AND would then send the piece with the list, so the
            // whole test can pass on a broken build there. It fires whenever the finder ticks inside
            // the window, which it did on every run here (the mutation run in the handoff note).
            Thread.Sleep(300);
            Assert.Equal(0, Volatile.Read(ref finds));

            knownGate.SetResult();

            WaitFor(() => c.Snapshot().Cards.Count == 1, "the known name said once, as a card");
            var card = Assert.Single(c.Snapshot().Cards);
            Assert.Equal("Contoso", card.Name);
            Assert.StartsWith("earlier meeting ", card.Source);
            Assert.Equal(0, Volatile.Read(ref findsBeforeKnown));
            Assert.Equal(1, Volatile.Read(ref maxInFlight));
            c.EndRecording();
        }

        /// <summary>
        /// Blocking defect 1, second half: when the known-names call FAILED, the text classified
        /// without the list is sent again once a later run has it - so a known name said once, in the
        /// first run, still becomes a card.
        /// </summary>
        [Fact]
        public void FindNames_KnownNamesLookupFailed_TextIsSentAgainOnceALaterRunHasTheList()
        {
            int knownCalls = 0;
            var finds = new List<string>();
            var speech = new ScriptedSpeech("Contoso called");
            var c = new LiveNamesController(new LiveNamesSeams
            {
                LoadSpeechToText = (s, ct) => Task.FromResult<ILiveSpeechToText>(speech),
                Chat = (payload, ct) =>
                {
                    if (IsKnownNamesCall(payload))
                    {
                        if (Interlocked.Increment(ref knownCalls) == 1) throw new DevThrottle.DevThrottleException("service unavailable", 503);
                        return Chat(payload, ct);
                    }
                    lock (finds) finds.Add(payload);
                    return Chat(payload, ct);
                },
                EarlierTranscripts = (cur, now) => new List<EarlierTranscript>
                {
                    new() { Recording = new EarlierRecording { Dir = "earlier", StartedUtc = now.AddHours(-2) }, Text = "we met Contoso" },
                },
                SignedIn = () => true,
                Tick = TimeSpan.FromMilliseconds(10),
                NameFindIntervalSeconds = 0.02,
            });
            c.BeginRecording(_dir, () => _clock, audioTapped: true);

            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");
            SpeakOnePiece(c);
            WaitFor(() => { lock (finds) return finds.Count >= 1; }, "the piece sent without the list");
            Assert.StartsWith("Earlier meetings not used", c.Snapshot().Error);
            Thread.Sleep(200);
            Assert.Empty(c.Snapshot().Cards);   // one mention, no list: not confirmed
            c.TurnOff();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Off, "off");

            c.TurnOn();   // the look-up succeeds this time

            WaitFor(() => c.Snapshot().Cards.Count == 1, "the earlier text, sent again with the list");
            Assert.Equal("Contoso", c.Snapshot().Cards[0].Name);
            lock (finds) Assert.Contains("Contoso called", finds[^1]);
            Assert.Equal(2, Volatile.Read(ref knownCalls));
            c.EndRecording();
        }

        /// <summary>
        /// Follow-up 1: a backlog longer than one call carries (here 2 pieces, after a chat outage)
        /// is sent oldest first over several calls - every piece reaches a successful call.
        /// </summary>
        [Fact]
        public void FindNames_BacklogLongerThanOneCall_EveryPieceReachesASuccessfulCall()
        {
            int failing = 1;
            var delivered = new List<List<int>>();
            var speech = new ScriptedSpeech("Acme 1", "Acme 2", "Acme 3", "Acme 4", "Acme 5");
            var c = new LiveNamesController(new LiveNamesSeams
            {
                LoadSpeechToText = (s, ct) => Task.FromResult<ILiveSpeechToText>(speech),
                Chat = (payload, ct) =>
                {
                    if (IsKnownNamesCall(payload)) return Chat(payload, ct);
                    if (Volatile.Read(ref failing) == 1) throw new DevThrottle.DevThrottleException("timeout", 408);
                    lock (delivered) delivered.Add(PieceIds(payload));
                    return Chat(payload, ct);
                },
                EarlierTranscripts = (cur, now) => new List<EarlierTranscript>(),
                SignedIn = () => true,
                Tick = TimeSpan.FromMilliseconds(10),
                NameFindIntervalSeconds = 0.02,
                MaxBatchPieces = 2,
            });
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");
            for (int i = 0; i < 5; i++) SpeakOnePiece(c);
            WaitFor(() => Volatile.Read(ref speech.Calls) == 5, "five pieces transcribed during the outage");
            Thread.Sleep(100);

            Volatile.Write(ref failing, 0);

            WaitFor(() => { lock (delivered) return delivered.SelectMany(x => x).Distinct().Count() == 5; }, "every piece delivered");
            lock (delivered)
            {
                Assert.All(delivered, ids => Assert.True(ids.Count <= 2, "a call carried more than MaxBatchPieces"));
                Assert.Equal(new[] { 1, 2 }, delivered[0]);   // oldest first
                Assert.Equal(new[] { 1, 2, 3, 4, 5 }, delivered.SelectMany(x => x).OrderBy(x => x));
            }
            c.EndRecording();
        }

        /// <summary>
        /// Follow-up 2: a card that falls due while a name-finding call is still waiting for its
        /// answer appears on time - the call does not hold the cards back.
        /// </summary>
        [Fact]
        public void Cards_DueWhileAChatCallIsInFlight_AppearWithoutWaitingForIt()
        {
            int finds = 0;
            var secondCallStarted = new ManualResetEventSlim(false);
            var speech = new ScriptedSpeech("Contoso and Fabrikam", "more talk");
            var c = new LiveNamesController(new LiveNamesSeams
            {
                LoadSpeechToText = (s, ct) => Task.FromResult<ILiveSpeechToText>(speech),
                Chat = async (payload, ct) =>
                {
                    if (IsKnownNamesCall(payload))
                        return LiveNamesTestChat.Answer("{\"names\":[{\"name\":\"Contoso\",\"about\":\"a customer\",\"meeting\":1},{\"name\":\"Fabrikam\",\"about\":\"a partner\",\"meeting\":1}]}");
                    if (Interlocked.Increment(ref finds) >= 2)
                    {
                        secondCallStarted.Set();
                        await Task.Delay(Timeout.Infinite, ct);   // answers only when cancelled
                    }
                    var ids = PieceIds(payload);
                    return LiveNamesTestChat.Answer(JsonSerializer.Serialize(new
                    {
                        names = new[]
                        {
                            new { name = "Contoso", about = "", kind = "company", lines = ids.Take(1).ToArray() },
                            new { name = "Fabrikam", about = "", kind = "company", lines = ids.Take(1).ToArray() },
                        },
                    }));
                },
                EarlierTranscripts = (cur, now) => new List<EarlierTranscript>
                {
                    new() { Recording = new EarlierRecording { Dir = "earlier", StartedUtc = now.AddHours(-2) }, Text = "Contoso and Fabrikam" },
                },
                SignedIn = () => true,
                Tick = TimeSpan.FromMilliseconds(10),
                NameFindIntervalSeconds = 0.02,
            });
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            _clock = 10;
            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");
            SpeakOnePiece(c);
            WaitFor(() => c.Snapshot().Cards.Count == 1, "the first card");   // the second waits its minute
            SpeakOnePiece(c);
            Assert.True(secondCallStarted.Wait(TimeSpan.FromSeconds(10)), "the second name-finding call never started");

            _clock = 75;   // the second card is due now, while that call is still in flight

            WaitFor(() => c.Snapshot().Cards.Count == 2, "the second card during the call");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(LogPath, c.EndRecording());   // the stop cancels the call in flight
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"the stop waited {sw.Elapsed.TotalSeconds:F1}s for the chat call");
        }

        /// <summary>
        /// Follow-up 3: speech still in progress at the switch-off or the stop (no pause after it yet)
        /// is flushed, transcribed and kept in the trial log - not thrown away.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Stop_SpeechStillInProgress_IsFlushedIntoTheTrialLog(bool turnOffFirst)
        {
            var speech = new ScriptedSpeech("the last words");
            var c = NewController(speech);
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");
            SpeakWithoutPausing(c);
            Thread.Sleep(100);
            Assert.Equal(0, Volatile.Read(ref speech.Calls));   // nothing cut yet: still talking

            if (turnOffFirst)
            {
                c.TurnOff();
                WaitFor(() => c.Snapshot().State == LiveNamesState.Off, "off");
            }
            Assert.Equal(LogPath, c.EndRecording());

            using var log = JsonDocument.Parse(File.ReadAllText(LogPath));
            var piece = Assert.Single(log.RootElement.GetProperty("pieces").EnumerateArray());
            Assert.Equal("the last words", piece.GetProperty("text").GetString());
            Assert.InRange(piece.GetProperty("end").GetDouble() - piece.GetProperty("start").GetDouble(), 0.9, 1.1);
        }

        /// <summary>
        /// Follow-up 5: a run still busy when the stop's wait runs out does NOT get a trial log written
        /// early (it would miss its end and its last piece), and none is written later either, into a
        /// folder the recorder has already handed to the post-recording passes. The stop says so in
        /// the log instead. A run that ends inside the wait is covered by the tests above.
        /// </summary>
        [Fact]
        public void EndRecording_RunStillBusyWhenTheWaitRunsOut_WritesNoLogEarlyOrLate()
        {
            var busy = new BlockingSpeech("slow words");
            var c = new LiveNamesController(new LiveNamesSeams
            {
                LoadSpeechToText = (s, ct) => Task.FromResult<ILiveSpeechToText>(busy),
                Chat = Chat,
                EarlierTranscripts = (cur, now) => new List<EarlierTranscript>(),
                SignedIn = () => true,
                Tick = TimeSpan.FromMilliseconds(10),
                NameFindIntervalSeconds = 0.02,
                StopWait = TimeSpan.FromMilliseconds(200),
                RecordingStopDrainTimeout = TimeSpan.FromSeconds(30),
            });
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");
            SpeakOnePiece(c);
            Assert.True(busy.Started.Wait(TimeSpan.FromSeconds(10)), "the transcription never started");

            Assert.Null(c.EndRecording());
            Assert.False(File.Exists(LogPath), "live-names.json was written while the run was still going");

            busy.Release();
            Assert.True(busy.Returned.Wait(TimeSpan.FromSeconds(10)), "the transcription never returned");
            Thread.Sleep(300);   // the old code wrote by now; a late write would land here
            Assert.False(File.Exists(LogPath), "live-names.json was written after the stop had returned");
        }

        /// <summary>
        /// Self-review: text heard at the end of a run, whose name-finding call was cancelled by the
        /// switch-off, is classified by the next run - not skipped - and the two runs' chat calls
        /// never overlap.
        /// </summary>
        [Fact]
        public void FindNames_SwitchedOffBeforeTheTextWasClassified_TheNextRunClassifiesIt()
        {
            int hang = 1, inFlight = 0, maxInFlight = 0;
            var hanging = new ManualResetEventSlim(false);
            var speech = new ScriptedSpeech("Contoso called");
            var c = new LiveNamesController(new LiveNamesSeams
            {
                LoadSpeechToText = (s, ct) => Task.FromResult<ILiveSpeechToText>(speech),
                Chat = async (payload, ct) =>
                {
                    InterlockedMax(ref maxInFlight, Interlocked.Increment(ref inFlight));
                    try
                    {
                        if (!IsKnownNamesCall(payload) && Volatile.Read(ref hang) == 1)
                        {
                            hanging.Set();
                            await Task.Delay(Timeout.Infinite, ct);
                        }
                        return await Chat(payload, ct);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref inFlight);
                    }
                },
                EarlierTranscripts = (cur, now) => new List<EarlierTranscript>
                {
                    new() { Recording = new EarlierRecording { Dir = "earlier", StartedUtc = now.AddHours(-2) }, Text = "we met Contoso" },
                },
                SignedIn = () => true,
                Tick = TimeSpan.FromMilliseconds(10),
                NameFindIntervalSeconds = 0.02,
            });
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            c.TurnOn();
            WaitFor(() => c.Snapshot().State == LiveNamesState.Listening, "listening");
            SpeakOnePiece(c);
            Assert.True(hanging.Wait(TimeSpan.FromSeconds(10)), "the name-finding call never started");
            c.TurnOff();   // cancels that call: the piece was never classified
            WaitFor(() => c.Snapshot().State == LiveNamesState.Off, "off");
            Volatile.Write(ref hang, 0);

            c.TurnOn();

            WaitFor(() => c.Snapshot().Cards.Count == 1, "the previous run's text, classified by this run");
            Assert.Equal("Contoso", c.Snapshot().Cards[0].Name);
            Assert.Equal(1, Volatile.Read(ref maxInFlight));
            c.EndRecording();
        }

        /// <summary>Speech-to-text that is busy until released, and ignores cancellation meanwhile.
        /// Awaits a TaskCompletionSource: no thread is blocked while it waits.</summary>
        private sealed class BlockingSpeech : ILiveSpeechToText
        {
            private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly string _text;
            public BlockingSpeech(string text) { _text = text; }
            public ManualResetEventSlim Started { get; } = new(false);
            public ManualResetEventSlim Returned { get; } = new(false);
            public void Release() => _release.TrySetResult();
            public async Task<string> TranscribeAsync(float[] samples, CancellationToken ct)
            {
                Started.Set();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(20));
                Returned.Set();
                return _text;
            }
            public void Dispose() { }
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
        }

        [Fact]
        public void OnAudio_WhileOff_DoesNothing()
        {
            var c = NewController(new ScriptedSpeech("x"));
            c.BeginRecording(_dir, () => _clock, audioTapped: true);
            SpeakOnePiece(c);
            Assert.Null(c.Snapshot().LagSeconds);
        }
    }
}

namespace AgentEyes.Tests
{
    /// <summary>Issue #270: reading earlier transcripts from a real (temporary) recordings folder.</summary>
    public sealed class LiveNamesEarlierTranscriptTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "agenteyes-livenames-earlier", Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private string Recording(string leaf, DateTime startedUtc, string? transcript)
        {
            string dir = Path.Combine(_root, leaf);
            Directory.CreateDirectory(dir);
            var m = new Manifest { Mode = "audio", Label = leaf, CreatedUtc = startedUtc.ToString("o") };
            if (transcript != null)
            {
                File.WriteAllText(Path.Combine(dir, "transcript.json"),
                    "[{\"StartSeconds\":0.0,\"EndSeconds\":2.0,\"Text\":\"" + transcript + "\"}]");
                m.Transcript = "transcript.json";
            }
            ManifestStore.Replace(dir, m);
            return dir;
        }

        [Fact]
        public void ReadEarlier_TwelveHourWindow_ReadsOnlyTranscribedRecordingsInsideIt()
        {
            var now = new DateTime(2026, 12, 5, 15, 0, 0, DateTimeKind.Utc);
            Recording("in-11h", now.AddHours(-11), "we met Contoso");
            Recording("out-13h", now.AddHours(-13), "too old");
            Recording("in-untranscribed", now.AddHours(-1), null);
            string current = Recording("current", now, "this meeting");

            var earlier = KnownNamesSource.ReadEarlier(_root, current, now);

            var only = Assert.Single(earlier);
            Assert.Equal("we met Contoso", only.Text);
            Assert.Equal(now.AddHours(-11), only.Recording.StartedUtc);
        }

        [Fact]
        public void ReadEarlier_MissingFolder_IsNoRecordings()
        {
            Assert.Empty(KnownNamesSource.ReadEarlier(Path.Combine(_root, "nope"), null, DateTime.UtcNow));
        }
    }
}
