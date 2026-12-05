using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AgentEyes.LiveNames
{
    /// <summary>
    /// The trial log (issue #270, scope 7): live-names.json in the recording folder, written at the
    /// stop of a recording in which live names were switched on. It is how the owner and the agents
    /// judge the trial afterwards - the live transcript pieces with their lag, every candidate with
    /// when it was first heard and whether and when it was shown, and the cards.
    ///
    /// It holds what was SAID (names and live text), so it stays in the recording folder beside the
    /// recording it came from, and goes wherever that recording goes.
    /// </summary>
    internal sealed class LiveNamesLog
    {
        public int Version { get; init; } = 1;
        public string Model { get; init; } = LiveNamesSettings.ModelName;
        public SettingsEntry Settings { get; init; } = new();
        public List<Session> Sessions { get; init; } = new();
        public List<KnownEntry> KnownNames { get; init; } = new();
        public List<PieceEntry> Pieces { get; init; } = new();
        public List<CandidateEntry> Candidates { get; init; } = new();
        public List<CardEntry> Cards { get; init; } = new();
        public List<ErrorEntry> Errors { get; init; } = new();

        /// <summary>One on-to-off span of the feature within the recording.</summary>
        internal sealed class Session
        {
            public int Index { get; set; }
            public double OnAtSeconds { get; set; }
            public double? OffAtSeconds { get; set; }
            public string? EndReason { get; set; }
            public int DroppedPieces { get; set; }
        }

        internal sealed class SettingsEntry
        {
            public double PieceSilenceSeconds { get; init; } = LiveNamesSettings.PieceSilenceSeconds;
            public double MaxPieceSeconds { get; init; } = LiveNamesSettings.MaxPieceSeconds;
            public double NameFindIntervalSeconds { get; init; } = LiveNamesSettings.NameFindIntervalSeconds;
            public double CardSpacingSeconds { get; init; } = LiveNamesSettings.CardSpacingSeconds;
            public int MaxVisibleCards { get; init; } = LiveNamesSettings.MaxVisibleCards;
            public int PiecesToConfirm { get; init; } = LiveNamesSettings.PiecesToConfirm;
            public double KnownNamesLookbackHours { get; init; } = LiveNamesSettings.KnownNamesLookbackHours;
        }

        internal sealed class KnownEntry
        {
            public string Name { get; init; } = "";
            public string About { get; init; } = "";
            public string Source { get; init; } = "";
        }

        internal sealed class PieceEntry
        {
            public int Id { get; init; }
            public string Stream { get; init; } = "";
            public double Start { get; init; }
            public double End { get; init; }
            public string Text { get; init; } = "";
            public double Lag { get; init; }
        }

        internal sealed class CandidateEntry
        {
            public string Name { get; init; } = "";
            public string About { get; init; } = "";
            public bool Known { get; init; }
            public string? KnownSource { get; init; }
            public List<int> Pieces { get; init; } = new();
            public double FirstHeardSeconds { get; init; }
            public double? ConfirmedAtSeconds { get; init; }
            public bool Shown { get; init; }
            public double? ShownAtSeconds { get; init; }
        }

        internal sealed class CardEntry
        {
            public string Name { get; init; } = "";
            public string About { get; init; } = "";
            public string Source { get; init; } = "";
            public double ShownAtSeconds { get; init; }
        }

        internal sealed class ErrorEntry
        {
            public double AtSeconds { get; init; }
            public string Message { get; init; } = "";
        }

        /// <summary>Pure: a snapshot of the recording's live-names state. Called under the owner's lock.</summary>
        internal static LiveNamesLog From(
            IReadOnlyList<KnownName>? known,
            IReadOnlyList<LivePiece> pieces,
            NameCardRules rules,
            IReadOnlyList<Session> sessions,
            IReadOnlyList<ErrorEntry> errors) => new()
        {
            Sessions = sessions.Select(s => new Session
            {
                Index = s.Index,
                OnAtSeconds = s.OnAtSeconds,
                OffAtSeconds = s.OffAtSeconds,
                EndReason = s.EndReason,
                DroppedPieces = s.DroppedPieces,
            }).ToList(),
            KnownNames = (known ?? Array.Empty<KnownName>())
                .Select(k => new KnownEntry { Name = k.Name, About = k.About, Source = k.Source }).ToList(),
            Pieces = pieces.Select(p => new PieceEntry
            {
                Id = p.Id, Stream = p.Stream, Start = p.Start, End = p.End, Text = p.Text, Lag = p.LagSeconds,
            }).ToList(),
            Candidates = rules.Candidates.Select(c => new CandidateEntry
            {
                Name = c.Name,
                About = c.About,
                Known = c.Known,
                KnownSource = c.KnownSource,
                Pieces = c.Pieces.ToList(),
                FirstHeardSeconds = Math.Round(c.FirstHeardSeconds, 2),
                ConfirmedAtSeconds = c.ConfirmedAtSeconds is double conf ? Math.Round(conf, 1) : null,
                Shown = c.ShownAtSeconds != null,
                ShownAtSeconds = c.ShownAtSeconds,
            }).ToList(),
            Cards = rules.AllShown.Select(c => new CardEntry
            {
                Name = c.Name, About = c.About, Source = c.Source, ShownAtSeconds = c.ShownAtSeconds,
            }).ToList(),
            Errors = errors.ToList(),
        };

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        public static string ToJson(LiveNamesLog log) => JsonSerializer.Serialize(log, JsonOpts);

        /// <summary>Write the log; a temp file is renamed into place so a reader never sees half of it.</summary>
        public static void Write(string path, LiveNamesLog log)
        {
            Log.Info($"[LiveNamesLog] Write: path={path} pieces={log.Pieces.Count} candidates={log.Candidates.Count} cards={log.Cards.Count}");
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, ToJson(log));
            File.Move(tmp, path, overwrite: true);
            Log.Info("[LiveNamesLog] Write: done");
        }
    }
}
