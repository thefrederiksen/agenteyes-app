using System;
using System.Threading;

namespace AgentEyes
{
    /// <summary>
    /// The one check every recording start passes before it touches the recordings folder (issue #264):
    ///
    ///   * no recording may start while the recordings folder is being MOVED - a recording written into
    ///     the old folder mid-move would be left behind, or deleted with it;
    ///   * no recording may start while the CONFIGURED folder is missing (unmounted drive, OneDrive not
    ///     signed in) - AgentEyes neither creates it nor falls back to the default.
    ///
    /// Called by the Record button, always-on, the REST <c>/record/start</c> (all through
    /// <see cref="RecordingService"/> / the always-on engine) and <see cref="RecordingPaths.NewDir"/>.
    /// The move flag is per process: the move runs inside the tray app, which is where recordings
    /// are started from.
    /// </summary>
    internal static class RecordingGuard
    {
        private static int _moves;

        /// <summary>The sentence a refused start carries while a move runs.</summary>
        public const string MoveInProgressMessage =
            "a recordings-folder move is in progress - recording is refused until the move finishes or is cancelled.";

        /// <summary>True while a recordings-folder move runs in this process.</summary>
        public static bool MoveInProgress => Volatile.Read(ref _moves) > 0;

        /// <summary>
        /// Mark a move as running until the returned handle is disposed. Disposing twice is harmless.
        /// </summary>
        public static IDisposable BeginMove(string from, string to)
        {
            Interlocked.Increment(ref _moves);
            Log.Info($"[RecordingGuard] BeginMove: {from} -> {to}; recording is refused until it ends");
            return new MoveHandle(from, to);
        }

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

        private sealed class MoveHandle : IDisposable
        {
            private readonly string _from;
            private readonly string _to;
            private int _disposed;

            public MoveHandle(string from, string to) { _from = from; _to = to; }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                Interlocked.Decrement(ref _moves);
                Log.Info($"[RecordingGuard] EndMove: {_from} -> {_to}; recording is allowed again");
            }
        }
    }
}
