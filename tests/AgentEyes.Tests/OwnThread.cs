using System;
using System.Threading;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Issues #189 and #248 - the test-host rule for BLOCKING work: a test that must bound a call
    /// which blocks (an ffmpeg run, a process wait) runs it on its OWN thread and joins it with a
    /// bound. Never <c>Task.Run</c>: that parks the blocking call on a pool thread for its whole run,
    /// and on a 4-core runner whose pool is not growing the call itself waits in the pool's queue
    /// first. #248's watchdog test measured 39.5 s against a 5 s limit with a Stopwatch started
    /// before its Task.Run; with the pool capped, that Task.Run never started at all in 90 s.
    /// See docs/testing/test-host-threads.md.
    /// </summary>
    internal static class OwnThread
    {
        /// <summary>Run <paramref name="work"/> on a new thread and wait up to <paramref name="bound"/>.
        /// Returns whether it finished and what it threw (null if it returned normally). A thread
        /// still running at the bound is a background thread, so it cannot keep the test host alive.</summary>
        public static (bool Finished, Exception? Error) Run(Action work, TimeSpan bound, string name)
        {
            Exception? error = null;
            var t = new Thread(() =>
            {
                try { work(); }
                catch (Exception ex) { error = ex; }
            }) { IsBackground = true, Name = name };
            t.Start();
            bool finished = t.Join(bound);
            return (finished, finished ? error : null);
        }
    }
}
