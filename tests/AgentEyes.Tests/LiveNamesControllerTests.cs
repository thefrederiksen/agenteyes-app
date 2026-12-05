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
            public Task<string> TranscribeAsync(float[] samples, CancellationToken ct) =>
                Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : "");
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
            WaitFor(() => Volatile.Read(ref calls) >= 1, "the failing call");
            Assert.StartsWith("Name finding failed", c.Snapshot().Error);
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
