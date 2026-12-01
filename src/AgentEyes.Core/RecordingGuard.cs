using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AgentEyes
{
    /// <summary>
    /// The one check every recording start passes before it touches the recordings folder, and the
    /// exclusion between a recordings-folder move and every background pass that writes there (issue #264):
    ///
    ///   * no recording may start while the recordings folder is being MOVED - a recording written into
    ///     the old folder mid-move would be left behind, or deleted with it;
    ///   * no recording may start while the CONFIGURED folder is missing (unmounted drive, OneDrive not
    ///     signed in) - AgentEyes neither creates it nor falls back to the default;
    ///   * no work that deletes, rewrites or creates files under the recordings root - the repair pass
    ///     (resume, titles, thumbnails, housekeeping), post-recording processing, always-on, subtitle
    ///     burning, translation, Library thumbnails, deleting a recording - runs while a move or a
    ///     switch holds the root, and a move or a switch cannot begin while any of that work runs.
    ///
    /// The last rule is ONE decision taken under ONE lock (<see cref="Gate"/>): a piece of work takes a
    /// <see cref="TryEnterRootWork"/> hold for as long as it touches the folder, and
    /// <see cref="TryBeginMove"/> grants the move only when no hold is out. A work hold asked for while
    /// the move runs is refused. There is no window in which both run, because the check and the grant
    /// are the same statement for both sides (review gate on PR #265: housekeeping deleted a recording
    /// the move had not copied yet, because the move only looked at recording state).
    ///
    /// Called by the Record button, always-on, the REST <c>/record/start</c> (all through
    /// <see cref="RecordingService"/> / the always-on engine) and <see cref="RecordingPaths.NewDir"/>.
    /// The move flag and the holds are per process: the move runs inside the tray app, which is where
    /// recordings are started and where the background passes run.
    /// </summary>
    internal static class RecordingGuard
    {
        private static readonly object Gate = new();
        private static readonly Dictionary<long, string> Holds = new();
        private static long _nextHoldId;
        private static int _moves;

        /// <summary>The sentence a refused start carries while a move runs.</summary>
        public const string MoveInProgressMessage =
            "a recordings-folder move is in progress - recording is refused until the move finishes or is cancelled.";

        /// <summary>The sentence a refused piece of background work carries while a move runs.</summary>
        public const string MoveHoldsRootMessage =
            "a recordings-folder move is in progress - nothing in the recordings folder is changed until it finishes or is cancelled.";

        /// <summary>
        /// Raised (outside the lock, on the thread that ended it) when a move or a switch ends, whether
        /// it finished, failed or was refused. Work that was refused during the move - a post-recording
        /// run, a repair tick - listens to this to run again against whichever folder is current now.
        /// </summary>
        public static event Action? MoveEnded;

        /// <summary>True while a recordings-folder move runs in this process.</summary>
        public static bool MoveInProgress => Volatile.Read(ref _moves) > 0;

        /// <summary>What holds the recordings root right now ("repair pass (timer)", "always-on"), or empty.</summary>
        public static IReadOnlyList<string> RootWork
        {
            get { lock (Gate) return Holds.Values.ToList(); }
        }

        /// <summary>
        /// Take a hold on the recordings root for work that deletes, rewrites or creates files there.
        /// Returns false (and a null hold) while a move or a switch holds the root; the caller then does
        /// NOT do the work. Dispose the hold when the work is finished; disposing twice is harmless.
        /// Holds nest: a repair pass holds the root and the post-recording resume inside it holds it too.
        /// </summary>
        public static bool TryEnterRootWork(string what, out IDisposable? hold)
        {
            if (string.IsNullOrWhiteSpace(what)) throw new ArgumentException("what is required", nameof(what));
            long id;
            lock (Gate)
            {
                if (_moves > 0)
                {
                    hold = null;
                    Log.Info($"[RecordingGuard] TryEnterRootWork: refused {what} - a recordings-folder move holds the root");
                    return false;
                }
                id = ++_nextHoldId;
                Holds[id] = what;
            }
            Log.Info($"[RecordingGuard] TryEnterRootWork: {what} holds the recordings root (hold #{id})");
            hold = new WorkHold(id, what);
            return true;
        }

        /// <summary>
        /// <see cref="TryEnterRootWork"/> for work a person or a caller asked for, which is owed an
        /// answer: throws a <see cref="UsageException"/> with <see cref="MoveHoldsRootMessage"/> when refused.
        /// </summary>
        public static IDisposable EnterRootWork(string what)
        {
            if (TryEnterRootWork(what, out var hold)) return hold!;
            throw new UsageException(MoveHoldsRootMessage);
        }

        /// <summary>
        /// Begin a move or a switch: granted only when no work holds the recordings root, and from then
        /// on every <see cref="TryEnterRootWork"/> and every recording start is refused until the
        /// returned handle is disposed. Returns null with the handle when granted, otherwise the
        /// refusal sentence (naming what holds the root) and a null handle.
        /// </summary>
        public static string? TryBeginMove(string from, string to, out IDisposable? move)
        {
            List<string> busy;
            lock (Gate)
            {
                busy = Holds.Values.Distinct().ToList();
                if (busy.Count == 0) _moves++;
            }
            if (busy.Count > 0)
            {
                move = null;
                string refusal = BusyRootMessage(busy);
                Log.Info($"[RecordingGuard] TryBeginMove: refused {from} -> {to} - {refusal}");
                return refusal;
            }
            Log.Info($"[RecordingGuard] BeginMove: {from} -> {to}; recording and background work are refused until it ends");
            move = new MoveHandle(from, to);
            return null;
        }

        /// <summary>
        /// <see cref="TryBeginMove"/> that throws a <see cref="RecordingsMoveException"/> with the
        /// refusal when work holds the root.
        /// </summary>
        public static IDisposable BeginMove(string from, string to)
        {
            string? refusal = TryBeginMove(from, to, out var move);
            if (refusal != null) throw new RecordingsMoveException(refusal);
            return move!;
        }

        /// <summary>The refusal sentence for a move while work holds the root. Pure; unit-tested.</summary>
        public static string BusyRootMessage(IReadOnlyCollection<string> holders) =>
            "AgentEyes is still working in the recordings folder (" + string.Join(", ", holders)
            + "). Wait for it to finish, then change the recordings folder.";

        /// <summary>Why a recording cannot start right now, or null when it can.</summary>
        public static string? RefusalReason()
        {
            if (MoveInProgress) return MoveInProgressMessage;
            return RecordingsFolderSetting.MissingFolderMessage();
        }

        /// <summary>Throw a <see cref="UsageException"/> with the reason when a recording cannot start.</summary>
        public static void EnsureCanRecord(string who)
        {
            string? why = RefusalReason();
            if (why == null) return;
            Log.Warn($"[RecordingGuard] EnsureCanRecord: refused {who} - {why}");
            throw new UsageException(why);
        }

        private static void RaiseMoveEnded()
        {
            var handlers = MoveEnded;
            if (handlers == null) return;
            foreach (Action h in handlers.GetInvocationList())
            {
                try { h(); }
                catch (Exception ex) { Log.Error("[RecordingGuard] MoveEnded handler FAILED", ex); }
            }
        }

        private sealed class WorkHold : IDisposable
        {
            private readonly long _id;
            private readonly string _what;
            private int _disposed;

            public WorkHold(long id, string what) { _id = id; _what = what; }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                lock (Gate) Holds.Remove(_id);
                Log.Info($"[RecordingGuard] ExitRootWork: {_what} released the recordings root (hold #{_id})");
            }
        }

        private sealed class MoveHandle : IDisposable
        {
            private readonly string _from;
            private readonly string _to;
            private int _disposed;

            public MoveHandle(string from, string to) { _from = from; _to = to; }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                lock (Gate) _moves--;
                Log.Info($"[RecordingGuard] EndMove: {_from} -> {_to}; recording and background work are allowed again");
                RaiseMoveEnded();
            }
        }
    }
}
