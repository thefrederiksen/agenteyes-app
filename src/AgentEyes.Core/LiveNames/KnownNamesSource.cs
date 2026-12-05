using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AgentEyes.Packaging;

namespace AgentEyes.LiveNames
{
    /// <summary>An earlier recording in the library: where it is and when it started.</summary>
    internal sealed class EarlierRecording
    {
        public string Dir { get; init; } = "";
        public DateTime StartedUtc { get; init; }
    }

    /// <summary>An earlier recording's transcript text, ready for the known-names call.</summary>
    internal sealed class EarlierTranscript
    {
        public EarlierRecording Recording { get; init; } = new();
        public string Text { get; init; } = "";
    }

    /// <summary>
    /// Names from earlier meetings (issue #270, scope 3): the recordings that started in the previous
    /// <see cref="LiveNamesSettings.KnownNamesLookbackHours"/> hours, read from the configured
    /// recordings folder, are given to ONE chat call that returns a short list of name + one line of
    /// who/what. That list is what fixes Whisper's sound-alike spellings and what confirms a name on
    /// a single mention.
    /// </summary>
    internal static class KnownNamesSource
    {
        /// <summary>
        /// Pure: the recordings inside the look-back window, newest first. A recording is in when it
        /// started no earlier than <paramref name="lookbackHours"/> before <paramref name="nowUtc"/>
        /// and no later than now; the current recording is never in, whatever its time.
        /// </summary>
        public static List<EarlierRecording> SelectWindow(
            IEnumerable<EarlierRecording> all, DateTime nowUtc, string? currentDir, double lookbackHours)
        {
            DateTime from = nowUtc.AddHours(-lookbackHours);
            string? current = currentDir == null ? null : Normalize(currentDir);
            return all
                .Where(r => r.StartedUtc >= from && r.StartedUtc <= nowUtc)
                .Where(r => current == null || !string.Equals(Normalize(r.Dir), current, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.StartedUtc)
                .ToList();
        }

        /// <summary>A directory path in one comparable form: full, without a trailing separator.</summary>
        private static string Normalize(string dir) =>
            Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        /// <summary>
        /// Every recording under <paramref name="root"/> with a readable manifest and start time. The
        /// library listing already leaves out a folder whose manifest cannot be read; a manifest with
        /// no parseable start is logged and left out here - it is not an earlier meeting this feature
        /// can place in time.
        /// </summary>
        public static List<EarlierRecording> ListRecordings(string root)
        {
            Log.Info($"[KnownNamesSource] ListRecordings: root={root}");
            var list = new List<EarlierRecording>();
            // The library's own listing: every folder with a readable manifest, the same set the
            // Library window and GET /recordings show.
            foreach (var r in RecordingLibrary.List(int.MaxValue, 0, root).Items)
            {
                if (!DateTime.TryParse(r.CreatedUtc, CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var started))
                {
                    Log.Warn($"[KnownNamesSource] ListRecordings: no parseable CreatedUtc in {r.Dir} ('{r.CreatedUtc}')");
                    continue;
                }
                list.Add(new EarlierRecording { Dir = r.Dir, StartedUtc = started.ToUniversalTime() });
            }
            Log.Info($"[KnownNamesSource] ListRecordings: {list.Count} recording(s)");
            return list;
        }

        /// <summary>
        /// The transcripts of the recordings in the window. A recording with no transcript yet (still
        /// being transcribed, or never) has nothing to contribute and is logged and skipped.
        /// </summary>
        public static List<EarlierTranscript> ReadEarlier(string root, string? currentDir, DateTime nowUtc)
        {
            Log.Info($"[KnownNamesSource] ReadEarlier: root={root} current={currentDir ?? "(none)"}");
            var window = SelectWindow(ListRecordings(root), nowUtc, currentDir, LiveNamesSettings.KnownNamesLookbackHours);
            var result = new List<EarlierTranscript>();
            foreach (var rec in window)
            {
                // Listed a moment ago from this same manifest; Load throws a clear error if it vanished.
                var view = RecordingLibrary.ReadTranscript(rec.Dir, Manifest.Load(rec.Dir));
                string text = view?.Text.Trim() ?? "";
                if (text.Length == 0)
                {
                    Log.Info($"[KnownNamesSource] ReadEarlier: {rec.Dir} has no transcript yet - skipped");
                    continue;
                }
                if (text.Length > LiveNamesSettings.KnownNamesCharsPerRecording)
                    text = TitleGenerator.Sample(text, LiveNamesSettings.KnownNamesCharsPerRecording);
                result.Add(new EarlierTranscript { Recording = rec, Text = text });
            }
            Log.Info($"[KnownNamesSource] ReadEarlier: {window.Count} in window, {result.Count} with a transcript");
            return result;
        }

        /// <summary>The chat payload: the earlier transcripts, numbered, within the total budget.</summary>
        internal static string BuildRequestBody(IReadOnlyList<EarlierTranscript> earlier, string model)
        {
            var sb = new StringBuilder();
            int budget = LiveNamesSettings.KnownNamesTotalChars;
            for (int i = 0; i < earlier.Count; i++)
            {
                string text = earlier[i].Text;
                int left = budget - sb.Length;
                if (left < 200) break;
                if (text.Length > left) text = TitleGenerator.Sample(text, left - 50);
                sb.Append("Meeting ").Append(i + 1).Append(":\n").Append(text).Append("\n\n");
            }

            return JsonSerializer.Serialize(new
            {
                model,
                temperature = 0.1,
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "You list the names that came up in earlier meeting transcripts so they can be "
                            + "recognised in a later meeting. List people, companies and organisations, and "
                            + "places. Spell each name correctly; the transcripts were made by speech recognition "
                            + "and may spell names by sound. For each name give one line of who or what it is, "
                            + "at most 12 words, taken only from what was said. No advice, no summaries. "
                            + "Leave out generic words that are not names. At most 40 names, the most important first. "
                            + "Reply with ONLY a JSON object: {\"names\": [{\"name\": ..., \"about\": ..., \"meeting\": <number>}]}. "
                            + "No prose, no code fences.",
                    },
                    new { role = "user", content = sb.ToString().TrimEnd() },
                },
            });
        }

        /// <summary>Parse the known-names answer; a meeting number out of range is refused.</summary>
        internal static List<KnownName> ParseResponse(string body, IReadOnlyList<EarlierTranscript> earlier)
        {
            string content = ChatContent.Of(body);
            var names = new List<KnownName>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                using var doc = JsonDocument.Parse(TitleGenerator.StripFences(content));
                foreach (var e in doc.RootElement.GetProperty("names").EnumerateArray())
                {
                    // One badly typed element is skipped on its own; it never costs the whole list.
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    string name = e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? "").Trim() : "";
                    if (name.Length == 0 || !seen.Add(NameCardRules.Key(name))) continue;
                    string about = e.TryGetProperty("about", out var a) && a.ValueKind == JsonValueKind.String ? (a.GetString() ?? "").Trim() : "";
                    int meeting = !e.TryGetProperty("meeting", out var mt) ? 0
                        : mt.ValueKind == JsonValueKind.Number && mt.TryGetInt32(out int mv) ? mv
                        : mt.ValueKind == JsonValueKind.String && int.TryParse(mt.GetString(), out int ms) ? ms
                        : 0;
                    if (meeting < 1 || meeting > earlier.Count)
                    {
                        // Without a valid meeting the card could not say WHICH earlier meeting, and a
                        // guessed time would be a wrong fact on screen. Left out, and said so.
                        Log.Warn($"[KnownNamesSource] ParseResponse: '{name}' names meeting {meeting} of {earlier.Count} - left out");
                        continue;
                    }
                    names.Add(new KnownName
                    {
                        Name = name,
                        About = about,
                        MeetingStartLocal = earlier[meeting - 1].Recording.StartedUtc.ToLocalTime(),
                    });
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new UsageException($"unexpected known-names response: {ChatContent.Snippet(content)}");
            }
            return names;
        }
    }

    /// <summary>Small shared helpers for reading a chat-completions answer.</summary>
    internal static class ChatContent
    {
        /// <summary>The first choice's message content.</summary>
        public static string Of(string body)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException)
            {
                throw new UsageException($"unexpected chat response: {Snippet(body)}");
            }
        }

        public static string Snippet(string text)
        {
            string oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return oneLine.Length <= 200 ? oneLine : oneLine[..200] + "...";
        }
    }
}
