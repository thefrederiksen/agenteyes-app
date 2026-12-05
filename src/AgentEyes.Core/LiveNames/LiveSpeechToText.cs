using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgentEyes.Packaging;
using Whisper.net;
using Whisper.net.Ggml;

namespace AgentEyes.LiveNames
{
    /// <summary>Turns one 16 kHz mono piece into text. One caller at a time.</summary>
    internal interface ILiveSpeechToText : IDisposable
    {
        Task<string> TranscribeAsync(float[] samples, CancellationToken ct);
    }

    /// <summary>
    /// Local Whisper (Whisper.net, <see cref="LiveNamesSettings.ModelName"/>, CPU) for the LIVE view
    /// only (issue #270). It is a separate job from the saved transcript, which is still made by
    /// DevThrottle after the recording - neither is ever a substitute for the other.
    /// </summary>
    internal sealed class WhisperLiveSpeechToText : ILiveSpeechToText
    {
        public static readonly GgmlType ModelType = GgmlType.BaseEn;

        private readonly WhisperFactory _factory;
        private readonly WhisperProcessor _processor;

        private WhisperLiveSpeechToText(WhisperFactory factory, WhisperProcessor processor)
        {
            _factory = factory;
            _processor = processor;
        }

        /// <summary>
        /// Fetch the model through <see cref="ModelStore"/> (reporting "downloading" first when it is not
        /// cached) and load it. Runs on the caller's background thread; never call it on the UI thread.
        /// </summary>
        public static async Task<ILiveSpeechToText> LoadAsync(Action<string> onState, CancellationToken ct)
        {
            Log.Info($"[WhisperLiveSpeechToText] LoadAsync: model={LiveNamesSettings.ModelName} cached={ModelStore.IsCached(ModelType)}");
            if (!ModelStore.IsCached(ModelType)) onState(LiveNamesState.Downloading);
            string path = await ModelStore.EnsureAsync(ModelType, ct);
            ct.ThrowIfCancellationRequested();

            onState(LiveNamesState.Loading);
            WhisperNative.EnsureLoadable();
            var factory = WhisperFactory.FromPath(path);
            try
            {
                var processor = factory.CreateBuilder()
                    .WithLanguage("en")
                    .WithThreads(LiveNamesSettings.WhisperThreads)
                    // Every piece stands alone: carrying the previous piece's text as context is how
                    // Whisper repeats itself on a quiet stretch.
                    .WithNoContext()
                    .Build();
                Log.Info($"[WhisperLiveSpeechToText] LoadAsync: loaded {path}, threads={LiveNamesSettings.WhisperThreads}");
                return new WhisperLiveSpeechToText(factory, processor);
            }
            catch (Exception ex)
            {
                Log.Error("[WhisperLiveSpeechToText] LoadAsync FAILED building the processor", ex);
                factory.Dispose();
                throw;
            }
        }

        public async Task<string> TranscribeAsync(float[] samples, CancellationToken ct)
        {
            var sb = new StringBuilder();
            await foreach (var segment in _processor.ProcessAsync(samples, ct))
            {
                string t = (segment.Text ?? "").Trim();
                if (t.Length == 0 || TitleGenerator.IsNonSpeechMarker(t)) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(t);
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            Log.Info("[WhisperLiveSpeechToText] Dispose");
            _processor.Dispose();
            _factory.Dispose();
        }
    }
}
