using System;
using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Threading;
using AgentEyes.LiveNames;
using Xunit;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Opt-in for tests that load the REAL Whisper model (issue #270). The live-names model
    /// (base.en, about 148 MB) is downloaded into the app's model cache on first use and loading it
    /// takes seconds of CPU, so the default gate - which must stay fast - runs these only when
    /// AGENTEYES_WHISPER_TESTS=1 is set. Everything else about live names is covered with fakes in
    /// the default gate (LiveNamesControllerTests).
    /// </summary>
    public sealed class WhisperOptInFactAttribute : FactAttribute
    {
        public const string Variable = "AGENTEYES_WHISPER_TESTS";

        public WhisperOptInFactAttribute()
        {
            if (Environment.GetEnvironmentVariable(Variable) != "1")
                Skip = $"loads the real Whisper base.en model - opt in with {Variable}=1 (issue #270)";
        }
    }

    public sealed class LiveNamesWhisperTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "agenteyes-livenames-whisper", Guid.NewGuid().ToString("N"));

        public LiveNamesWhisperTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        /// <summary>
        /// The real chain from a capture buffer to text: a sentence spoken by Windows TTS as 48 kHz
        /// 16-bit mono (the microphone's capture format), converted and cut by the live-names audio
        /// path, and transcribed by the real model loaded through ModelStore.
        /// </summary>
        [WhisperOptInFact]
        public void TranscribeAsync_SpokenSentenceThroughTheLivePath_ComesBackAsText()
        {
            string wav = Path.Combine(_dir, "speech.wav");
            using (var synth = new SpeechSynthesizer())
            {
                synth.SetOutputToWaveFile(wav, new SpeechAudioFormatInfo(48000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                synth.Speak("Good morning. Yesterday we spoke with the people at Microsoft about the budget.");
            }
            byte[] bytes = File.ReadAllBytes(wav);
            int dataAt = IndexOfData(bytes);
            var conv = new PcmTo16kMono(new PcmShape(48000, 1, 16, IsFloat: false));
            var cutter = new VadPieceCutter();
            var samples = new System.Collections.Generic.List<float>();
            for (int i = dataAt; i < bytes.Length; i += 4800)
            {
                int n = Math.Min(4800, bytes.Length - i);
                var chunk = new byte[n];
                Array.Copy(bytes, i, chunk, 0, n);
                samples.AddRange(conv.Convert(chunk, n));
            }
            samples.AddRange(new float[16000]);   // a second of silence ends the last piece
            var pieces = cutter.Push(samples.ToArray());
            Assert.NotEmpty(pieces);

            var states = new System.Collections.Generic.List<string>();
            using var stt = WhisperLiveSpeechToText.LoadAsync(states.Add, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Contains(LiveNamesState.Loading, states);

            string text = "";
            foreach (var p in pieces)
                text += " " + stt.TranscribeAsync(p.Samples, CancellationToken.None).GetAwaiter().GetResult();

            Assert.Contains("microsoft", text.ToLowerInvariant());
            Assert.Contains("budget", text.ToLowerInvariant());
        }

        /// <summary>Offset of the first sample: just after the "data" chunk header.</summary>
        private static int IndexOfData(byte[] wav)
        {
            for (int i = 12; i + 8 <= wav.Length; i++)
                if (wav[i] == 'd' && wav[i + 1] == 'a' && wav[i + 2] == 't' && wav[i + 3] == 'a')
                    return i + 8;
            throw new InvalidDataException("no data chunk in the synthesized WAV");
        }
    }
}
