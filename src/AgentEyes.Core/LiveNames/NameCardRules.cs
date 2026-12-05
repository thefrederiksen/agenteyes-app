using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AgentEyes.LiveNames
{
    /// <summary>A name known from an earlier meeting, with the time that meeting started.</summary>
    internal sealed class KnownName
    {
        public string Name { get; init; } = "";
        public string About { get; init; } = "";

        /// <summary>The earlier recording's start, local time - what the card shows as "HH:MM".</summary>
        public DateTime MeetingStartLocal { get; init; }

        public string Source => "earlier meeting " + MeetingStartLocal.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>One card on the HUD.</summary>
    internal sealed class NameCard
    {
        public string Name { get; init; } = "";
        public string About { get; init; } = "";

        /// <summary>"earlier meeting HH:MM" or "this meeting".</summary>
        public string Source { get; init; } = "";

        /// <summary>Recording time the card appeared, in seconds since the recording started.</summary>
        public double ShownAtSeconds { get; init; }
    }

    /// <summary>Everything known about one candidate name, for the trial log.</summary>
    internal sealed class NameCandidate
    {
        public string Name { get; set; } = "";
        public string About { get; set; } = "";
        public bool Known { get; set; }
        public string? KnownSource { get; set; }

        /// <summary>Distinct live pieces the name was heard in.</summary>
        public SortedSet<int> Pieces { get; } = new();

        /// <summary>Recording time it was first heard.</summary>
        public double FirstHeardSeconds { get; set; }

        public double? ConfirmedAtSeconds { get; set; }
        public double? ShownAtSeconds { get; set; }
    }

    /// <summary>
    /// THE "SLOW AND SPARSE" DECISION (issue #270), as a pure class with an injected clock.
    ///
    ///  - A candidate is shown only once CONFIRMED: it matches a known name from an earlier meeting,
    ///    or it has been heard in at least <see cref="LiveNamesSettings.PiecesToConfirm"/> separate
    ///    live pieces. A single mention is never enough.
    ///  - Confirmed names wait in a first-in first-out queue.
    ///  - At most one new card per <see cref="LiveNamesSettings.CardSpacingSeconds"/>.
    ///  - At most <see cref="LiveNamesSettings.MaxVisibleCards"/> cards visible; the oldest drops off.
    ///  - A name is never shown twice in one recording, even after it has dropped off.
    ///
    /// Not thread-safe: the owner serialises calls.
    /// </summary>
    internal sealed class NameCardRules
    {
        private readonly Func<double> _now;
        private readonly double _spacing;
        private readonly int _maxVisible;
        private readonly int _piecesToConfirm;

        private readonly Dictionary<string, NameCandidate> _candidates = new(StringComparer.Ordinal);
        private readonly List<NameCandidate> _order = new();
        private readonly Queue<NameCandidate> _pending = new();
        private readonly HashSet<string> _shown = new(StringComparer.Ordinal);
        private readonly List<NameCard> _visible = new();
        private readonly List<NameCard> _allShown = new();
        private double? _lastShownAt;

        public NameCardRules(Func<double> nowSeconds)
            : this(nowSeconds, LiveNamesSettings.CardSpacingSeconds, LiveNamesSettings.MaxVisibleCards,
                   LiveNamesSettings.PiecesToConfirm)
        {
        }

        public NameCardRules(Func<double> nowSeconds, double spacingSeconds, int maxVisible, int piecesToConfirm)
        {
            _now = nowSeconds ?? throw new ArgumentNullException(nameof(nowSeconds));
            if (maxVisible < 1) throw new ArgumentOutOfRangeException(nameof(maxVisible));
            if (piecesToConfirm < 1) throw new ArgumentOutOfRangeException(nameof(piecesToConfirm));
            _spacing = spacingSeconds;
            _maxVisible = maxVisible;
            _piecesToConfirm = piecesToConfirm;
        }

        /// <summary>Cards on screen, newest first.</summary>
        public IReadOnlyList<NameCard> Visible => _visible;

        /// <summary>Every card shown this recording, in the order shown (for the trial log).</summary>
        public IReadOnlyList<NameCard> AllShown => _allShown;

        /// <summary>Every candidate ever offered, in the order first heard (for the trial log).</summary>
        public IReadOnlyList<NameCandidate> Candidates => _order;

        /// <summary>Names already on a card this recording (as shown).</summary>
        public IEnumerable<string> ShownNames => _allShown.Select(c => c.Name);

        /// <summary>Candidates heard but not yet confirmed (as offered).</summary>
        public IEnumerable<string> UnconfirmedNames =>
            _order.Where(c => c.ConfirmedAtSeconds == null).Select(c => c.Name);

        public int PendingCount => _pending.Count;

        /// <summary>
        /// One sighting of a candidate: the live pieces it was heard in, and the matching known name
        /// when it is one. Repeated sightings accumulate pieces; a piece counts once however often it
        /// is reported.
        /// </summary>
        public void Offer(string name, string about, IEnumerable<int> pieceIds, double firstHeardSeconds, KnownName? known)
        {
            string key = Key(name);
            if (key.Length == 0) return;

            if (!_candidates.TryGetValue(key, out var c))
            {
                c = new NameCandidate { Name = name.Trim(), About = about.Trim(), FirstHeardSeconds = firstHeardSeconds };
                _candidates[key] = c;
                _order.Add(c);
            }
            else if (c.About.Length == 0 && about.Trim().Length > 0)
            {
                c.About = about.Trim();
            }

            foreach (int p in pieceIds) c.Pieces.Add(p);
            if (firstHeardSeconds < c.FirstHeardSeconds) c.FirstHeardSeconds = firstHeardSeconds;
            if (known != null && !c.Known)
            {
                c.Known = true;
                c.KnownSource = known.Source;
                if (c.About.Length == 0) c.About = known.About;
            }

            if (c.ConfirmedAtSeconds == null && (c.Known || c.Pieces.Count >= _piecesToConfirm))
            {
                c.ConfirmedAtSeconds = _now();
                if (!_shown.Contains(key)) _pending.Enqueue(c);
            }
        }

        /// <summary>
        /// Show the next confirmed name if the spacing allows; returns the new card, or null. Called
        /// on a steady tick, so a queued name appears as soon as its turn comes.
        /// </summary>
        public NameCard? Tick()
        {
            if (_pending.Count == 0) return null;
            double now = _now();
            if (_lastShownAt is double last && now - last < _spacing) return null;

            var c = _pending.Dequeue();
            string key = Key(c.Name);
            if (!_shown.Add(key)) return null;   // never twice (cannot happen: enqueued once)

            var card = new NameCard
            {
                Name = c.Name,
                About = c.About,
                Source = c.Known ? c.KnownSource! : "this meeting",
                ShownAtSeconds = Math.Round(now, 1),
            };
            c.ShownAtSeconds = card.ShownAtSeconds;
            _lastShownAt = now;
            _visible.Insert(0, card);
            while (_visible.Count > _maxVisible) _visible.RemoveAt(_visible.Count - 1);
            _allShown.Add(card);
            return card;
        }

        /// <summary>
        /// The identity of a name: case, surrounding punctuation and repeated whitespace do not make
        /// two names different ("Acme Corp." and "acme corp" are one).
        /// </summary>
        internal static string Key(string name)
        {
            var sb = new StringBuilder();
            bool space = false;
            foreach (char ch in (name ?? "").Trim().Trim('.', ',', ';', ':', '!', '?', '"', '\'').ToLowerInvariant())
            {
                if (char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
                if (space) { sb.Append(' '); space = false; }
                sb.Append(ch);
            }
            return sb.ToString();
        }
    }
}
