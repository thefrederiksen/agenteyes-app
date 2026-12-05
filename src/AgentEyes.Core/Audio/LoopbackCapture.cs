using System;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AgentEyes.Audio
{
    /// <summary>
    /// Captures system audio output ("what you hear") via WASAPI loopback - the reliable way to
    /// record a movie/video playing on the machine, independent of any microphone. Writes the
    /// device's native mix format; convert to 16 kHz mono downstream (ffmpeg) for transcription.
    ///
    /// Issue #126: WASAPI loopback delivers NO capture callbacks while the render endpoint is idle
    /// (nothing playing), so silent stretches would be missing entirely and the recorded timeline
    /// would collapse - audible content would slide to the front and mix onto the video at the
    /// wrong time. To keep the timeline intact, a silent keep-alive stream is played on the same
    /// endpoint for the whole capture, which keeps the audio engine active so loopback delivers
    /// continuous buffers (real silence included).
    /// </summary>
    internal sealed class LoopbackCapture : IDisposable
    {
        private readonly WasapiLoopbackCapture _capture;
        private readonly ManualResetEventSlim _stopped = new(false);
        private WaveFileWriter? _writer;
        private System.IO.Stream? _sink;
        private IWavePlayer? _keepAlive;
        private bool _isRecording;

        public WaveFormat Format => _capture.WaveFormat;

        /// <summary>
        /// Issue #270: the raw captured bytes in <see cref="Format"/>, for an in-process listener (live
        /// names). Raised on the capture thread AFTER the buffer is written to the file or stream, with
        /// the buffer the capture owns: a handler reads it and returns, and must never keep or change it.
        /// </summary>
        public event Action<byte[], int>? PcmAvailable;

        /// <summary>The shape of the bytes <see cref="PcmAvailable"/> carries. A WAVE_FORMAT_EXTENSIBLE
        /// mix format says float through its sub-format, not its encoding tag.</summary>
        public LiveNames.PcmShape PcmShape
        {
            get
            {
                var f = _capture.WaveFormat;
                bool isFloat = f is WaveFormatExtensible ext
                    ? ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT
                    : f.Encoding == WaveFormatEncoding.IeeeFloat;
                return new LiveNames.PcmShape(f.SampleRate, f.Channels, f.BitsPerSample, isFloat);
            }
        }

        /// <summary>Peak amplitude of the most recent buffer, 0.0 - 1.0.</summary>
        public event Action<float>? LevelChanged;

        /// <summary>Peak and sum of squares of the most recent buffer (all channels), for a
        /// per-second RMS (issue #72).</summary>
        public event Action<AudioLevel>? BufferLevel;

        public LoopbackCapture()
        {
            _capture = new WasapiLoopbackCapture(); // default render device
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
        }

        public void Start(string wavPath)
        {
            if (_isRecording) return;
            _writer = new WaveFileWriter(wavPath, _capture.WaveFormat);
            _stopped.Reset();
            // Start the silence keep-alive BEFORE the capture so the endpoint is already active
            // when the first loopback buffer is requested (issue #126).
            StartSilenceKeepAlive();
            _isRecording = true;
            _capture.StartRecording();
        }

        /// <summary>
        /// Issue #66: stream the raw loopback samples (the device's native format, 32-bit float) into
        /// <paramref name="sink"/> instead of a WAV file - always-on feeds them to its ffmpeg through a
        /// named pipe, because ffmpeg has no WASAPI loopback input of its own. A null sink captures for
        /// the level meter only. The keep-alive runs either way: without it an idle endpoint delivers
        /// no buffers at all and the stream would lose the silences (issue #126).
        /// </summary>
        public void StartToStream(System.IO.Stream? sink)
        {
            if (_isRecording) return;
            _sink = sink;
            _stopped.Reset();
            StartSilenceKeepAlive();
            _isRecording = true;
            _capture.StartRecording();
        }

        /// <summary>
        /// Play inaudible silence on the default render endpoint to keep the audio engine streaming,
        /// so WASAPI loopback delivers continuous buffers even when no other app is producing sound.
        /// Best-effort: if it cannot start, capture still works but idle-silence stretches may be lost.
        /// </summary>
        private void StartSilenceKeepAlive()
        {
            try
            {
                var player = new WasapiOut(AudioClientShareMode.Shared, 200);
                player.Init(new SilenceProvider(_capture.WaveFormat));
                player.Play();
                _keepAlive = player;
            }
            catch (Exception ex)
            {
                Log.Warn($"loopback silence keep-alive unavailable ({ex.Message}); "
                    + "idle-silence stretches may collapse the system-audio timeline");
            }
        }

        private void StopSilenceKeepAlive()
        {
            try { _keepAlive?.Stop(); } catch { }
            _keepAlive?.Dispose();
            _keepAlive = null;
        }

        public void Stop()
        {
            if (!_isRecording) return;
            _isRecording = false;
            _capture.StopRecording();
            // Issue #125: StopRecording() is asynchronous - the final DataAvailable buffers arrive
            // on the capture thread and RecordingStopped fires only after they have all been
            // delivered. Wait for that event (bounded) instead of a fixed sleep so the tail is not
            // dropped; the writer is flushed/disposed in the RecordingStopped handler.
            if (!_stopped.Wait(TimeSpan.FromSeconds(2)))
                Log.Warn("loopback stop timed out waiting for final buffers; flushing what arrived");
            // Stop the keep-alive only after the capture has drained, so the tail is not cut short.
            StopSilenceKeepAlive();
            _writer?.Flush();
            _writer?.Dispose();
            _writer = null;
            _sink = null;
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            _writer?.Flush();
            _stopped.Set();
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            _writer?.Write(e.Buffer, 0, e.BytesRecorded);
            var sink = _sink;
            if (sink != null)
            {
                try { sink.Write(e.Buffer, 0, e.BytesRecorded); }
                catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException)
                {
                    // The reader (always-on's ffmpeg) has gone. Say so once and stop writing; the
                    // always-on supervisor sees the exited process and restarts the whole capture.
                    _sink = null;
                    Log.Warn($"[LoopbackCapture] OnDataAvailable: the system-sound stream reader went away ({ex.Message}); no longer streaming");
                }
            }
            PcmAvailable?.Invoke(e.Buffer, e.BytesRecorded);

            // Mix format is 32-bit IEEE float.
            float peak = 0f;
            double sumSquares = 0.0;
            int samples = 0;
            for (int i = 0; i + 3 < e.BytesRecorded; i += 4)
            {
                float v = Math.Abs(BitConverter.ToSingle(e.Buffer, i));
                if (v > peak) peak = v;
                sumSquares += (double)v * v;
                samples++;
            }
            LevelChanged?.Invoke(peak);
            BufferLevel?.Invoke(new AudioLevel(peak, sumSquares, samples));
        }

        public void Dispose()
        {
            if (_isRecording)
            {
                try { _capture.StopRecording(); } catch { }
            }
            StopSilenceKeepAlive();
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            _capture.Dispose();
            _writer?.Dispose();
            _stopped.Dispose();
        }
    }
}
