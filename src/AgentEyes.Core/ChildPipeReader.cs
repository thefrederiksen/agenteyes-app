using System;
using System.IO;
using System.Threading;

namespace AgentEyes
{
    /// <summary>
    /// Issues #189 and #248: drains one redirected stream of a child process, line by line, on a
    /// DEDICATED thread - never on the thread pool.
    ///
    /// Why not <c>Process.BeginErrorReadLine</c> / <c>BeginOutputReadLine</c>: on Windows the
    /// redirected pipes are opened for synchronous I/O, so each async read is a blocking
    /// <c>ReadFile</c> running on a pool thread for the whole life of the child (measured:
    /// <c>AsyncOverSyncWithIoCancellation</c> -> <c>RandomAccess.ReadAtOffset</c> on pool workers).
    /// Worse, <c>Process.WaitForExit()</c> then waits, synchronously, for those pool-hosted readers to
    /// reach end-of-stream - a sync-over-async wait whose completion needs ANOTHER pool thread. Under a
    /// pool that cannot grow (a CPU-saturated 4-core runner) that wait never finishes: the test host
    /// hung for 10 minutes in the #189 positive control. A dedicated reader needs nothing from the
    /// pool, so waiting for it can never starve or deadlock it.
    /// </summary>
    internal sealed class ChildPipeReader
    {
        private readonly Thread _thread;
        private readonly string _label;
        private Exception? _error;

        private ChildPipeReader(TextReader source, Action<string> onLine, string label)
        {
            _label = label;
            _thread = new Thread(() => Drain(source, onLine))
            {
                IsBackground = true,
                Name = "child pipe reader: " + label,
            };
        }

        /// <summary>Start draining <paramref name="source"/> on its own thread, calling
        /// <paramref name="onLine"/> for every line (never with null) until end-of-stream.</summary>
        public static ChildPipeReader Start(TextReader source, Action<string> onLine, string label)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(onLine);
            var reader = new ChildPipeReader(source, onLine, label);
            reader._thread.Start();
            return reader;
        }

        private void Drain(TextReader source, Action<string> onLine)
        {
            try
            {
                string? line;
                while ((line = source.ReadLine()) != null) onLine(line);
            }
            catch (Exception ex)
            {
                // Entry point of a thread: an exception here would end the whole process. It is
                // kept and rethrown by Join, on the thread that is waiting for the child.
                Log.Error($"[ChildPipeReader] {_label}: reading the child's stream failed", ex);
                _error = ex;
            }
        }

        /// <summary>
        /// Wait until the stream has reached end-of-stream (the child exited and closed it) and every
        /// line has been delivered. Rethrows what the reader failed with. Call after the child has
        /// exited; a child that has exited has closed its end of the pipe, so this returns promptly.
        /// </summary>
        public void Join()
        {
            _thread.Join();
            if (_error != null)
                throw new IOException($"reading the child's output ({_label}) failed: {_error.Message}", _error);
        }
    }
}
