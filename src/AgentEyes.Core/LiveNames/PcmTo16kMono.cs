using System;

namespace AgentEyes.LiveNames
{
    /// <summary>The sample layout of one capture stream, as its capture delivers it.</summary>
    internal readonly record struct PcmShape(int SampleRate, int Channels, int BitsPerSample, bool IsFloat)
    {
        public int BytesPerFrame => Channels * (BitsPerSample / 8);

        public override string ToString() =>
            $"{SampleRate} Hz, {Channels} ch, {BitsPerSample}-bit {(IsFloat ? "float" : "PCM")}";
    }

    /// <summary>
    /// Turns one capture stream's raw buffers into 16 kHz mono float samples for Whisper (issue #270).
    ///
    /// Stateful, one instance per stream: a capture delivers its audio in 50 ms buffers, and the
    /// resampler's position carries across them so no sample is dropped or doubled at a buffer edge.
    /// Downsampling averages every input frame that falls in one output sample's span - a box filter,
    /// which keeps the worst of the aliasing out of speech without the cost of a proper FIR on the
    /// capture thread. Upsampling (a rate below 16 kHz) repeats samples. Both are enough for a speech
    /// model; neither ever touches what is written to the recording.
    ///
    /// Supported shapes are 16-bit PCM (the microphone) and 32-bit float (WASAPI loopback). Anything
    /// else is refused when the converter is built, never mis-read at run time.
    /// </summary>
    internal sealed class PcmTo16kMono
    {
        private readonly PcmShape _shape;
        private readonly double _inputPerOutput;
        private double _phase;
        private double _sum;
        private int _count;

        public PcmTo16kMono(PcmShape shape)
        {
            if (shape.SampleRate <= 0 || shape.Channels <= 0)
                throw new ArgumentException($"unusable audio shape: {shape}", nameof(shape));
            bool supported = (!shape.IsFloat && shape.BitsPerSample == 16) || (shape.IsFloat && shape.BitsPerSample == 32);
            if (!supported)
                throw new NotSupportedException(
                    $"live names cannot read {shape} audio - only 16-bit PCM and 32-bit float are supported");
            _shape = shape;
            _inputPerOutput = (double)shape.SampleRate / LiveNamesSettings.SampleRate;
        }

        public PcmShape Shape => _shape;

        /// <summary>
        /// Convert <paramref name="count"/> bytes of <paramref name="buffer"/> and return the 16 kHz mono
        /// samples they complete. A trailing partial frame (never produced by NAudio) is ignored.
        /// </summary>
        public float[] Convert(byte[] buffer, int count)
        {
            int frameBytes = _shape.BytesPerFrame;
            int frames = count / frameBytes;
            if (frames == 0) return Array.Empty<float>();

            // Upper bound on the output: the frames this buffer covers at 16 kHz, plus one for the
            // phase carried in from the previous buffer.
            var output = new float[(int)Math.Ceiling(frames / _inputPerOutput) + 1];
            int written = 0;

            for (int f = 0; f < frames; f++)
            {
                float mono = ReadMonoFrame(buffer, f * frameBytes);

                if (_inputPerOutput <= 1.0)
                {
                    // Upsampling (or 16 kHz already): emit this sample once per output step it covers.
                    _phase += 1.0 / _inputPerOutput;
                    while (_phase >= 1.0)
                    {
                        output[written++] = mono;
                        _phase -= 1.0;
                    }
                    continue;
                }

                _sum += mono;
                _count++;
                _phase += 1.0;
                if (_phase >= _inputPerOutput)
                {
                    output[written++] = (float)(_sum / _count);
                    _phase -= _inputPerOutput;
                    _sum = 0;
                    _count = 0;
                }
            }

            if (written == output.Length) return output;
            Array.Resize(ref output, written);
            return output;
        }

        private float ReadMonoFrame(byte[] buffer, int offset)
        {
            float acc = 0f;
            int channels = _shape.Channels;
            if (_shape.IsFloat)
            {
                for (int c = 0; c < channels; c++)
                    acc += BitConverter.ToSingle(buffer, offset + c * 4);
            }
            else
            {
                for (int c = 0; c < channels; c++)
                {
                    int i = offset + c * 2;
                    acc += (short)(buffer[i] | (buffer[i + 1] << 8)) / 32768f;
                }
            }
            return acc / channels;
        }
    }
}
