using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Whisper.net.Ggml;

namespace AgentEyes.Packaging
{
    /// <summary>
    /// Locates / downloads the Whisper GGML model. Cached under %LOCALAPPDATA%/AgentEyes/models.
    /// Download-once with a clear error if it fails - no silent fallback to "no transcript".
    /// </summary>
    internal static class ModelStore
    {
        public static GgmlType DefaultType => GgmlType.Base;

        /// <summary>Pure: where a given model type is cached.</summary>
        public static string PathFor(GgmlType type)
        {
            string dir = Path.Combine(AppDataPaths.Root, "models");
            return Path.Combine(dir, $"ggml-{type.ToString().ToLowerInvariant()}.bin");
        }

        /// <summary>True when the model is already on disk, i.e. <see cref="EnsureAsync"/> will not download.</summary>
        public static bool IsCached(GgmlType type)
        {
            string path = PathFor(type);
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }

        /// <summary>
        /// The cached model's path, downloading it first when it is not cached. The download goes to a
        /// ".part" file that is renamed into place only once complete (issue #270): the live-names
        /// feature can be switched off mid-download, and a cancelled or failed download must never
        /// leave a truncated file that the next call would take for the model.
        /// </summary>
        public static async Task<string> EnsureAsync(GgmlType type, CancellationToken ct = default)
        {
            string path = PathFor(type);
            if (IsCached(type))
            {
                return path;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Unique per download: switching live names off and on during a first download starts a
            // second one while the cancelled one may still hold its file.
            string part = $"{path}.{Guid.NewGuid():N}.part";
            Log.Info($"[ModelStore] EnsureAsync: downloading Whisper model ({type}) to {path}");
            Console.WriteLine($"  downloading Whisper model ({type}) - one time ...");

            try
            {
                using (var modelStream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(type, cancellationToken: ct))
                using (var fileWriter = File.Create(part))
                {
                    await modelStream.CopyToAsync(fileWriter, ct);
                }
                File.Move(part, path, overwrite: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                DeletePart(part);
                Log.Info($"[ModelStore] EnsureAsync: download of {type} cancelled");
                throw;
            }
            catch (Exception ex)
            {
                DeletePart(part);
                Log.Error($"[ModelStore] EnsureAsync FAILED: {type}", ex);
                throw new UsageException(
                    $"failed to download Whisper model ({type}): {ex.Message}. Check connectivity, then retry.");
            }

            Log.Info($"[ModelStore] EnsureAsync: {type} ready ({new FileInfo(path).Length} bytes)");
            return path;
        }

        private static void DeletePart(string part)
        {
            if (!File.Exists(part)) return;
            try { File.Delete(part); }
            catch (Exception ex) { Log.Warn($"[ModelStore] could not delete the partial download {part}: {ex.Message}"); }
        }
    }
}
