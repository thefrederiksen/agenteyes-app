using System;
using System.IO;
using System.Text.Json;

namespace AgentEyes
{
    /// <summary>
    /// The recordings folder the owner chose in Settings (issue #264), persisted to
    /// <c>%LOCALAPPDATA%\AgentEyes\recordings-folder.json</c>.
    ///
    /// It lives in CORE, in its own small file, and not in the App's config.json, because the
    /// standalone CLI (<c>agenteyes.exe</c>) runs without the app and must resolve exactly the same
    /// folder: <see cref="AppDataPaths.RecordingsRoot"/> - and through it <see cref="RecordingPaths.Root"/>
    /// - asks this class, so every reader of the recordings folder (library, CLI, headless host, REST
    /// API, repair, housekeeping, thumbnails, always-on default clips) follows the setting.
    ///
    /// Empty or absent means today's default, <c>Videos\AgentEyes</c>. A configured folder is
    /// returned AS IS even when it does not exist: this class never creates it and never falls back
    /// to the default (an unmounted drive or a signed-out OneDrive must be SEEN, not papered over).
    /// <see cref="MissingConfiguredFolder"/> reports that case and <see cref="RecordingGuard"/> refuses
    /// to record into it.
    ///
    /// A setting file that exists but cannot be read is an ERROR, not a reason to use the default:
    /// recording into the default while the owner believes recordings go to OneDrive is exactly the
    /// silent fallback the method forbids.
    /// </summary>
    internal static class RecordingsFolderSetting
    {
        /// <summary>The file name under <see cref="AppDataPaths.Root"/>.</summary>
        public const string FileName = "recordings-folder.json";

        private static readonly object Gate = new();
        private static bool _loaded;
        private static string? _configured;

        /// <summary>Where the setting is stored.</summary>
        public static string FilePath => Path.Combine(AppDataPaths.Root, FileName);

        /// <summary>Today's default recordings folder: <c>Videos\AgentEyes</c>.</summary>
        public static string DefaultRoot => Path.Combine(AppDataPaths.Videos, AppDataPaths.ProductFolder);

        /// <summary>The configured folder, or null when none is set (the default applies).</summary>
        public static string? Configured
        {
            get
            {
                lock (Gate)
                {
                    if (!_loaded)
                    {
                        _configured = ReadFile(FilePath);
                        _loaded = true;
                        Log.Info($"[RecordingsFolderSetting] Configured: loaded {(_configured ?? "(none - default)")} from {FilePath}");
                    }
                    return _configured;
                }
            }
        }

        /// <summary>The recordings folder in effect: the configured one, else the default.</summary>
        public static string Root => Resolve(Configured, DefaultRoot);

        /// <summary>True when the owner has chosen a folder (the default is not in effect).</summary>
        public static bool IsConfigured => Configured != null;

        /// <summary>
        /// The folder in effect for a configured value. Pure. Empty/whitespace/null -> the default;
        /// anything else -> that folder, made absolute and stripped of a trailing separator.
        /// </summary>
        public static string Resolve(string? configured, string defaultRoot)
        {
            if (string.IsNullOrWhiteSpace(defaultRoot)) throw new ArgumentException("the default recordings folder is empty", nameof(defaultRoot));
            if (string.IsNullOrWhiteSpace(configured)) return defaultRoot;
            return Normalize(configured!);
        }

        /// <summary>A folder path made absolute with no trailing separator (a drive root keeps its own).</summary>
        public static string Normalize(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("the folder is empty", nameof(folder));
            string full = Path.GetFullPath(folder.Trim());
            string trimmed = Path.TrimEndingDirectorySeparator(full);
            return trimmed.Length == 0 ? full : trimmed;
        }

        /// <summary>
        /// The configured folder when it is set and does NOT exist right now, else null. This is the
        /// "unmounted drive / OneDrive not signed in" case: it is reported, and recording is refused,
        /// but the folder is never created here.
        /// </summary>
        public static string? MissingConfiguredFolder()
        {
            string? configured = Configured;
            if (configured == null) return null;
            string root = Resolve(configured, DefaultRoot);
            return Directory.Exists(root) ? null : root;
        }

        /// <summary>The user-facing sentence for a missing configured folder, or null when there is none.</summary>
        public static string? MissingFolderMessage()
        {
            string? missing = MissingConfiguredFolder();
            return missing == null ? null : MissingMessage(missing);
        }

        /// <summary>The user-facing sentence for a missing configured folder. Pure.</summary>
        public static string MissingMessage(string folder) =>
            $"The recordings folder {folder} does not exist (is the drive connected, or OneDrive signed in?). "
            + "AgentEyes will not record until that folder is there, or until you choose another folder in "
            + "Settings -> Storage -> Recordings folder.";

        /// <summary>
        /// The folder for an "Open recordings folder" action. The DEFAULT folder is created when it
        /// does not exist yet (a fresh install, as before issue #264); a CONFIGURED folder that is
        /// missing is never created - that throws with <see cref="MissingMessage"/> for the caller to show.
        /// </summary>
        public static string PrepareToOpen() => RequireRoot("open");

        /// <summary>
        /// The recordings folder for anything that opens it, watches it or writes into it (issue #264,
        /// AC10). This is the ONE place a recordings root may be created: the DEFAULT folder is created
        /// when it does not exist yet (a fresh install); a CONFIGURED folder that is missing is never
        /// created - that throws with <see cref="MissingMessage"/> for the caller to show. Every caller
        /// that used to call Directory.CreateDirectory on the root (or on a folder under it, which
        /// creates the root too) goes through here instead.
        /// </summary>
        /// <param name="who">What is asking, for the log.</param>
        public static string RequireRoot(string who)
        {
            string? missing = MissingConfiguredFolder();
            if (missing != null)
            {
                Log.Warn($"[RecordingsFolderSetting] RequireRoot({who}): refused, {missing} is missing");
                throw new InvalidOperationException(MissingMessage(missing));
            }
            string root = Root;
            Directory.CreateDirectory(root);
            Log.Info($"[RecordingsFolderSetting] RequireRoot({who}): {root}");
            return root;
        }

        /// <summary>
        /// Persist a new recordings folder and use it from now on, in this process. Null or empty
        /// resets to the default. Written to a temp file and moved into place, so a crash mid-write
        /// never leaves a half-written setting.
        /// </summary>
        public static void Set(string? folder)
        {
            string? value = string.IsNullOrWhiteSpace(folder) ? null : Normalize(folder!);
            Log.Info($"[RecordingsFolderSetting] Set: {(value ?? "(default)")}");
            lock (Gate)
            {
                WriteFile(FilePath, value);
                _configured = value;
                _loaded = true;
            }
            Log.Info($"[RecordingsFolderSetting] Set: done, root is now {Root}");
        }

        /// <summary>Forget the cached value so the next read comes from the file. For tests.</summary>
        internal static void ReloadForTests()
        {
            lock (Gate) { _loaded = false; _configured = null; }
        }

        /// <summary>
        /// Read a setting file. Absent file -> null (the default). A file that exists and cannot be
        /// parsed throws with the path and the fix - it is never silently treated as the default.
        /// </summary>
        public static string? ReadFile(string path)
        {
            if (!File.Exists(path)) return null;
            string text = File.ReadAllText(path);
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("the file is not a JSON object");
                if (!doc.RootElement.TryGetProperty("Folder", out var f) || f.ValueKind == JsonValueKind.Null) return null;
                if (f.ValueKind != JsonValueKind.String) throw new InvalidDataException("\"Folder\" is not a string");
                string? value = f.GetString();
                return string.IsNullOrWhiteSpace(value) ? null : Normalize(value!);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or NotSupportedException)
            {
                throw new InvalidOperationException(
                    $"The recordings-folder setting {path} cannot be read ({ex.Message}). Fix or delete that file "
                    + "(deleting it returns AgentEyes to the default Videos\\AgentEyes folder).", ex);
            }
        }

        /// <summary>Write a setting file atomically (temp file, then move over the old one).</summary>
        public static void WriteFile(string path, string? folder)
        {
            string dir = Path.GetDirectoryName(path) ?? throw new ArgumentException($"no directory in {path}", nameof(path));
            Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(new SettingFile { Folder = folder }, new JsonSerializerOptions { WriteIndented = true });
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }

        private sealed class SettingFile
        {
            public string? Folder { get; set; }
        }
    }
}
