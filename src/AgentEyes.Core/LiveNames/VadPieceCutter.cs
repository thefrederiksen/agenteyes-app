using System;
using System.Collections.Generic;

namespace AgentEyes.LiveNames
{
    /// <summary>One piece of speech cut from a stream, in that stream's own time.</summary>
    internal sealed class VadPiece
    {
        public VadPiece(float[] samples, double startSeconds, double endSeconds)
        {
            Samples = samples;
            StartSeconds = startSeconds;
            EndSeconds = endSeconds;
        }

        /// <summary>16 kHz mono samples.</summary>
        public float[] Samples { get; }

        /// <summary>Where the piece starts, in seconds since the stream's first sample.</summary>
        public double StartSeconds { get; }

        /// <summary>Where the piece ends, in seconds since the stream's first sample.</summary>
        public double EndSeconds { get; }

        public double DurationSeconds => EndSeconds - StartSeconds;
    }

    /// <summary>
    /// Energy-based voice-activity detection that cuts a 16 kHz mono stream into pieces at pauses
    /// (issue #270): a piece starts on the first voiced 20 ms frame, ends after
    /// <see cref="LiveNamesSettings.PieceSilenceSeconds"/> of continuous silence, and is never longer
    /// than <see cref="LiveNamesSettings.MaxPieceSeconds"/> - a longer stretch of speech is cut at
    /// exactly that length and continues in the next piece. Silence on its own emits nothing.
    ///
    /// Pure and single-threaded: one instance per stream, fed from that stream's capture callback.
    /// The maximum is enforced in whole frames, and a frame is 320 samples, which divides the 10 s
    /// maximum exactly, so a piece can never run over it.
    /// </summary>
    internal sealed class VadPieceCutter
    {
        private readonly int _frameSamples;
        private readonly int _silenceSamples;
        private readonly int _maxSamples;
        private readonly int _minVoicedSamples;
        private readonly float _threshold;
        private readonly int _sampleRate;

        private readonly float[] _frame;
        private int _frameFill;
        private long _streamSamples;          // samples consumed into whole frames so far

        private readonly List<float> _piece = new();
        private long _pieceStart;
        private int _silenceRun;
        private int _voiced;

        public VadPieceCutter()
            : this(LiveNamesSettings.SampleRate, LiveNamesSettings.VoiceRmsThreshold,
                   LiveNamesSettings.PieceSilenceSeconds, LiveNamesSettings.MaxPieceSeconds,
                   LiveNamesSettings.MinVoicedSeconds)
        {
        }

        public VadPieceCutter(int sampleRate, float threshold, double silenceSeconds, double maxSeconds, double minVoicedSeconds)
        {
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            if (maxSeconds <= silenceSeconds) throw new ArgumentException("the maximum piece must be longer than the silence that ends one");
            _sampleRate = sampleRate;
            _threshold = threshold;
            _frameSamples = (int)Math.Round(sampleRate * LiveNamesSettings.FrameSeconds);
            _silenceSamples = (int)Math.Round(sampleRate * silenceSeconds);
            // Whole frames only, rounded DOWN: the maximum is a hard ceiling, never exceeded.
            _maxSamples = (int)(sampleRate * maxSeconds) / _frameSamples * _frameSamples;
            _minVoicedSamples = (int)Math.Round(sampleRate * minVoicedSeconds);
            _frame = new float[_frameSamples];
        }

        /// <summary>The longest piece this cutter can emit, in samples.</summary>
        public int MaxPieceSamples => _maxSamples;

        /// <summary>Feed samples; returns the pieces they completed (usually none).</summary>
        public List<VadPiece> Push(ReadOnlySpan<float> samples)
        {
            var done = new List<VadPiece>();
            int i = 0;
            while (i < samples.Length)
            {
                int take = Math.Min(_frameSamples - _frameFill, samples.Length - i);
                samples.Slice(i, take).CopyTo(_frame.AsSpan(_frameFill));
                _frameFill += take;
                i += take;
                if (_frameFill == _frameSamples)
                {
                    var piece = OnFrame();
                    if (piece != null) done.Add(piece);
                    _frameFill = 0;
                }
            }
            return done;
        }

        /// <summary>The stream ended: emit the piece in progress, if it holds enough speech.</summary>
        public VadPiece? Flush()
        {
            if (_piece.Count == 0) return null;
            return EmitPiece();
        }

        private VadPiece? OnFrame()
        {
            long frameStart = _streamSamples;
            _streamSamples += _frameSamples;
            bool voice = Rms(_frame) >= _threshold;

            if (_piece.Count == 0)
            {
                if (!voice) return null;
                _pieceStart = frameStart;
                _silenceRun = 0;
                _voiced = 0;
            }

            _piece.AddRange(_frame);
            if (voice)
            {
                _voiced += _frameSamples;
                _silenceRun = 0;
            }
            else
            {
                _silenceRun += _frameSamples;
            }

            if (_silenceRun >= _silenceSamples || _piece.Count >= _maxSamples)
                return EmitPiece();
            return null;
        }

        private VadPiece? EmitPiece()
        {
            bool enoughSpeech = _voiced >= _minVoicedSamples;
            VadPiece? piece = null;
            if (enoughSpeech)
            {
                double start = (double)_pieceStart / _sampleRate;
                piece = new VadPiece(_piece.ToArray(), start, start + (double)_piece.Count / _sampleRate);
            }
            _piece.Clear();
            _silenceRun = 0;
            _voiced = 0;
            return piece;
        }

        private static float Rms(float[] frame)
        {
            double sum = 0;
            foreach (float s in frame) sum += (double)s * s;
            return (float)Math.Sqrt(sum / frame.Length);
        }
    }
}
