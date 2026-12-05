using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using AgentEyes.Packaging;

namespace AgentEyes.LiveNames
{
    /// <summary>One transcribed live piece.</summary>
    internal sealed class LivePiece
    {
        public int Id { get; init; }

        /// <summary>"you" (microphone) or "them" (system sound).</summary>
        public string Stream { get; init; } = "";

        /// <summary>Recording time the piece starts and ends, in seconds since the recording started.</summary>
        public double Start { get; init; }
        public double End { get; init; }

        public string Text { get; init; } = "";

        /// <summary>Seconds from the piece being cut to its text being ready.</summary>
        public double LagSeconds { get; init; }
    }

    /// <summary>One candidate name returned by a name-finding call.</summary>
    internal sealed class FoundName
    {
        public string Name { get; init; } = "";
        public string About { get; init; } = "";
        public string Kind { get; init; } = "";

        /// <summary>The live pieces (from the batch sent) the name is mentioned in.</summary>
        public IReadOnlyList<int> Pieces { get; init; } = Array.Empty<int>();
    }

    /// <summary>
    /// The name-finding call (issue #270, scope 4): the new live text, the known names from earlier
    /// meetings and the names already shown go to ONE chat call, which returns candidate people,
    /// companies and places with the correct spelling, one line of who/what, and the pieces each was
    /// heard in. Names only - the prompt forbids hints, advice and summaries (owner decision).
    /// </summary>
    internal static class NameFinder
    {
        internal static string BuildRequestBody(
            IReadOnlyList<LivePiece> newPieces,
            IReadOnlyList<KnownName> known,
            IEnumerable<string> alreadyShown,
            IEnumerable<string> heardOnce,
            string model)
        {
            var user = new StringBuilder();
            user.Append("Known names from earlier meetings:\n");
            if (known.Count == 0) user.Append("(none)\n");
            foreach (var k in known) user.Append("- ").Append(k.Name).Append(": ").Append(k.About).Append('\n');

            user.Append("\nAlready shown (do not return these):\n");
            var shown = alreadyShown.ToList();
            if (shown.Count == 0) user.Append("(none)\n");
            foreach (var s in shown) user.Append("- ").Append(s).Append('\n');

            user.Append("\nHeard earlier in this meeting (use the same spelling if heard again):\n");
            var once = heardOnce.ToList();
            if (once.Count == 0) user.Append("(none)\n");
            foreach (var s in once) user.Append("- ").Append(s).Append('\n');

            user.Append("\nNew live transcript lines, numbered ([number] speaker: text):\n");
            foreach (var p in newPieces)
                user.Append('[').Append(p.Id).Append("] ").Append(p.Stream).Append(": ").Append(p.Text.Trim()).Append('\n');

            return JsonSerializer.Serialize(new
            {
                model,
                temperature = 0.1,
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "You pick out the names said in a live meeting transcript, so the listener can keep "
                            + "track of who is who. Return only proper names of people, companies and organisations, "
                            + "and places that are mentioned in the NEW lines. The transcript comes from speech "
                            + "recognition and spells names by sound: when a name sounds like a known name, use the "
                            + "known spelling exactly. For each name give one line of who or what it is, at most 12 "
                            + "words, taken from what was said or from the known list - never advice, hints, to-dos "
                            + "or summaries. Give the numbers of the new lines the name is mentioned in. Leave out "
                            + "anything already shown, and anything that is not clearly a name. "
                            + "Reply with ONLY a JSON object: {\"names\": [{\"name\": ..., \"about\": ..., "
                            + "\"kind\": \"person|company|place\", \"lines\": [<number>, ...]}]}. An empty list is a "
                            + "fine answer. No prose, no code fences.",
                    },
                    new { role = "user", content = user.ToString() },
                },
            });
        }

        /// <summary>
        /// Parse the answer. A line number that was not in the batch is dropped (a model inventing a
        /// sighting must not confirm a name), and a name with no valid line left is dropped with it.
        /// </summary>
        internal static List<FoundName> ParseResponse(string body, IReadOnlyCollection<int> batchIds)
        {
            string content = ChatContent.Of(body);
            var valid = new HashSet<int>(batchIds);
            var found = new List<FoundName>();
            try
            {
                using var doc = JsonDocument.Parse(TitleGenerator.StripFences(content));
                foreach (var e in doc.RootElement.GetProperty("names").EnumerateArray())
                {
                    // One badly typed element is skipped on its own; it never costs the whole batch.
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    string name = e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? "").Trim() : "";
                    if (name.Length == 0) continue;
                    var lines = new List<int>();
                    if (e.TryGetProperty("lines", out var l) && l.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var x in l.EnumerateArray())
                            if (LineNumber(x) is int id && valid.Contains(id) && !lines.Contains(id)) lines.Add(id);
                    }
                    if (lines.Count == 0)
                    {
                        Log.Info($"[NameFinder] ParseResponse: '{name}' cites no line from this batch - dropped");
                        continue;
                    }
                    found.Add(new FoundName
                    {
                        Name = name,
                        About = e.TryGetProperty("about", out var a) && a.ValueKind == JsonValueKind.String ? (a.GetString() ?? "").Trim() : "",
                        Kind = e.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? (k.GetString() ?? "").Trim() : "",
                        Pieces = lines,
                    });
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new UsageException($"unexpected name-finding response: {ChatContent.Snippet(content)}");
            }
            return found;
        }

        /// <summary>A line number as a JSON number or a numeric string ("12"); anything else is null.</summary>
        private static int? LineNumber(JsonElement x) => x.ValueKind switch
        {
            JsonValueKind.Number when x.TryGetInt32(out int n) => n,
            JsonValueKind.String when int.TryParse(x.GetString(), out int s) => s,
            _ => null,
        };
    }
}
