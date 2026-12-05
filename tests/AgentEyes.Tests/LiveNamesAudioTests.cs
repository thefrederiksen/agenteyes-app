using System;
using System.Collections.Generic;
using System.Linq;
using AgentEyes.LiveNames;
using Xunit;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Issue #270: the audio half of live names, on synthetic audio - the VAD piece cutter and the
    /// conversion of the capture formats to 16 kHz mono.
    /// </summary>
    public class LiveNamesAudioTests
    {
        private const int Rate = 16000;

        private static float[] Tone(double seconds, float amplitude = 0.3f) =>
            Enumerable.Range(0, (int)(seconds * Rate))
                .Select(i => amplitude * (float)Math.Sin(2 * Math.PI * 220 * i / Rate))
                .ToArray();

        private static float[] Silence(double seconds) => new float[(int)(seconds * Rate)];

        private static float[] Concat(params float[][] parts) => parts.SelectMany(p => p).ToArray();

        /// <summary>Feed in 50 ms chunks, the way a capture does, and flush at the end.</summary>
        private static List<VadPiece> Cut(float[] audio, bool flush = true)
        {
            var cutter = new VadPieceCutter();
            var pieces = new List<VadPiece>();
            for (int i = 0; i < audio.Length; i += 800)
                pieces.AddRange(cutter.Push(audio.AsSpan(i, Math.Min(800, audio.Length - i))));
            if (flush && cutter.Flush() is { } last) pieces.Add(last);
            return pieces;
        }

        // ---- the VAD piece cutter ---------------------------------------------------------------

        [Fact]
        public void Push_Silence_EmitsNothing()
        {
            Assert.Empty(Cut(Silence(30)));
        }

        [Fact]
        public void Push_ToneThenHalfSecondSilenceThenTone_SplitsIntoTwoPieces()
        {
            var pieces = Cut(Concat(Tone(2), Silence(0.6), Tone(1.5), Silence(1)));

            Assert.Equal(2, pieces.Count);
            Assert.Equal(0, pieces[0].StartSeconds, 2);
            Assert.InRange(pieces[1].StartSeconds, 2.55, 2.65);   // the second tone starts at 2.6 s
        }

        [Fact]
        public void Push_PauseShorterThanHalfASecond_DoesNotSplit()
        {
            var pieces = Cut(Concat(Tone(2), Silence(0.3), Tone(2), Silence(1)));
            Assert.Single(pieces);
        }

        [Fact]
        public void Push_TwentyFiveSecondsOfSpeech_NeverEmitsAPieceOverTenSeconds()
        {
            var cutter = new VadPieceCutter();
            var pieces = Cut(Tone(25));

            Assert.Equal(3, pieces.Count);
            Assert.All(pieces, p =>
            {
                Assert.True(p.Samples.Length <= cutter.MaxPieceSamples,
                    $"a piece of {p.Samples.Length} samples is over the {cutter.MaxPieceSamples}-sample maximum");
                Assert.True(p.DurationSeconds <= LiveNamesSettings.MaxPieceSeconds);
            });
            Assert.Equal(10.0, pieces[0].DurationSeconds, 3);
            Assert.Equal(10.0, pieces[1].StartSeconds, 3);
        }

        [Fact]
        public void Push_ClickShorterThanMinimumSpeech_IsDropped()
        {
            Assert.Empty(Cut(Concat(Silence(1), Tone(0.1), Silence(2))));
        }

        [Fact]
        public void Push_OddChunkSizes_GiveTheSamePiecesAsWholeFrames()
        {
            var audio = Concat(Tone(1.2), Silence(0.7), Tone(0.9), Silence(0.7));
            var cutter = new VadPieceCutter();
            var pieces = new List<VadPiece>();
            int i = 0, step = 1;
            while (i < audio.Length)
            {
                int n = Math.Min(step, audio.Length - i);
                pieces.AddRange(cutter.Push(audio.AsSpan(i, n)));
                i += n;
                step = step * 7 % 997 + 1;   // irregular sizes, crossing frame edges
            }

            Assert.Equal(Cut(audio, flush: false).Select(p => p.StartSeconds), pieces.Select(p => p.StartSeconds));
        }

        // ---- 16 kHz mono conversion ------------------------------------------------------------

        private static byte[] Pcm16(IEnumerable<short> samples) =>
            samples.SelectMany(s => new[] { (byte)(s & 0xFF), (byte)((s >> 8) & 0xFF) }).ToArray();

        [Fact]
        public void Convert_Mic48kPcm16_GivesOneThirdTheSamplesAtTheSameLevel()
        {
            var conv = new PcmTo16kMono(new PcmShape(48000, 1, 16, IsFloat: false));
            byte[] buffer = Pcm16(Enumerable.Repeat((short)16384, 2400));   // 50 ms at half scale

            float[] output = conv.Convert(buffer, buffer.Length);

            Assert.Equal(800, output.Length);
            Assert.All(output, s => Assert.Equal(0.5f, s, 3));
        }

        [Fact]
        public void Convert_LoopbackStereoFloat_AveragesTheChannels()
        {
            var conv = new PcmTo16kMono(new PcmShape(48000, 2, 32, IsFloat: true));
            var frames = Enumerable.Repeat(new[] { 0.8f, 0.2f }, 4800).SelectMany(f => f).ToArray();
            byte[] buffer = frames.SelectMany(BitConverter.GetBytes).ToArray();

            float[] output = conv.Convert(buffer, buffer.Length);

            Assert.Equal(1600, output.Length);
            Assert.All(output, s => Assert.Equal(0.5f, s, 4));
        }

        [Fact]
        public void Convert_44100AcrossManyBuffers_LosesAndAddsNoSamples()
        {
            var conv = new PcmTo16kMono(new PcmShape(44100, 1, 16, IsFloat: false));
            byte[] buffer = Pcm16(Enumerable.Repeat((short)1000, 441));   // 10 ms

            int total = 0;
            for (int i = 0; i < 100; i++) total += conv.Convert(buffer, buffer.Length).Length;   // one second

            Assert.InRange(total, 15999, 16000);
        }

        [Fact]
        public void Convert_PartialFrame_IsIgnored()
        {
            var conv = new PcmTo16kMono(new PcmShape(16000, 1, 16, IsFloat: false));
            Assert.Single(conv.Convert(new byte[] { 0, 64, 7 }, 3));
        }

        [Theory]
        [InlineData(24, false)]
        [InlineData(16, true)]
        [InlineData(8, false)]
        public void Constructor_UnsupportedShape_Throws(int bits, bool isFloat)
        {
            Assert.Throws<NotSupportedException>(() => new PcmTo16kMono(new PcmShape(48000, 2, bits, isFloat)));
        }
    }
}
