using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace AgentEyes.Video
{
    /// <summary>Run ffmpeg synchronously to completion (for extraction/transcode steps).</summary>
    internal static class Ffmpeg
    {
        /// <summary>
        /// Issue #128: how long a post-processing run's output time may stay frozen before the run
        /// is declared hung, killed, and failed. Generous against a slow machine (a healthy audio
        /// pass advances its output many seconds per wall-clock second) and short against "forever".
        /// </summary>
        public static readonly TimeSpan PostProcessStallTimeout = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Issue #128 round two (D4): a test-only override of <see cref="PostProcessStallTimeout"/>
        /// for the current async flow, so a test can drive a real stall through the PRODUCT stage
        /// runner (<see cref="AgentEyes.Audio.AudioMix.RunStage"/>) in seconds rather than a minute.
        /// AsyncLocal, not a static field: it cannot leak into a test running in parallel.
        /// </summary>
        internal static readonly System.Threading.AsyncLocal<TimeSpan?> PostProcessStallTimeoutOverride = new();

        /// <summary>
        /// Issue #151: a test-only observer of every ffmpeg child <see cref="RunCore"/> starts in the
        /// current async flow. It is how a test learns the pid of an ffmpeg it started THROUGH THE
        /// PRODUCT RUNNER, so that its failure path can kill exactly that process and nothing else -
        /// never a sweep over every ffmpeg on the machine, which on a developer machine includes a live
        /// recording's. AsyncLocal, like <see cref="PostProcessStallTimeoutOverride"/>: it flows into a
        /// Task.Run the test starts and cannot see a child started by a parallel test or by the product.
        /// Production never sets it.
        /// </summary>
        internal static readonly System.Threading.AsyncLocal<Action<Process>?> ChildStartedObserver = new();

        /// <summary>
        /// Issue #248: how often ffmpeg writes a progress block for the watchdog (-stats_period), and
        /// how often the waiting thread asks the watchdog whether the run has stalled. Together they
        /// bound how late a stall is reported: the output is frozen for at most the limit plus one
        /// poll interval when a prompt check fires (the tests allow one progress period of slack on
        /// top for a late wake-up).
        /// </summary>
        internal static readonly TimeSpan WatchdogProgressPeriod = TimeSpan.FromSeconds(1);
        internal static readonly TimeSpan WatchdogPollInterval = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// Issue #248: a test-only override of <see cref="WatchdogPollInterval"/> for the current
        /// async flow. Its one use is the control that proves the stall-timing test fails when the
        /// check is deliberately late. AsyncLocal like <see cref="PostProcessStallTimeoutOverride"/>.
        /// Production never sets it.
        /// </summary>
        internal static readonly System.Threading.AsyncLocal<TimeSpan?> WatchdogPollIntervalOverride = new();

        /// <summary>The stall bound a post-processing stage runs under right now.</summary>
        internal static TimeSpan CurrentPostProcessStallTimeout =>
            PostProcessStallTimeoutOverride.Value ?? PostProcessStallTimeout;

        /// <summary>Run ffmpeg to completion with no liveness guard.</summary>
        public static void Run(IReadOnlyList<string> args, string label) => RunCore(args, label, null);

        /// <summary>
        /// Issue #128: run ffmpeg to completion, but FAIL if its output time stops advancing for
        /// longer than <paramref name="stallTimeout"/>: the process tree is killed and a
        /// <see cref="UsageException"/> names the stage, the frozen output time and the bound.
        /// Use for stages whose output is continuous (audio/mux passes), where a frozen output time
        /// can only mean a hang - NOT for sparse-output stages such as scene extraction.
        /// </summary>
        public static void RunWatched(IReadOnlyList<string> args, string label, TimeSpan stallTimeout)
            => RunCore(args, label, stallTimeout);

        private static void RunCore(IReadOnlyList<string> args, string label, TimeSpan? stallTimeout)
        {
            string exe = FfmpegLocator.Ffmpeg();

            // Defensive: a null/empty arg means a path field upstream was not set. Fail clearly
            // (this is the class of bug that crashed Stop) rather than throwing deep inside Process.
            for (int i = 0; i < args.Count; i++)
            {
                if (string.IsNullOrEmpty(args[i]))
                {
                    string msg = $"internal error building ffmpeg command for '{label}': argument {i} is null/empty.";
                    Log.Error(msg);
                    throw new UsageException(msg);
                }
            }

            Log.Info($"ffmpeg [{label}]: {FfmpegArgs.ToCommandLine(exe, args)}");

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            if (stallTimeout != null)
            {
                // Machine-readable progress on stdout, one block per second, for the watchdog.
                psi.ArgumentList.Add("-progress");
                psi.ArgumentList.Add("pipe:1");
                psi.ArgumentList.Add("-stats_period");
                psi.ArgumentList.Add(WatchdogProgressPeriod.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            foreach (var a in args) psi.ArgumentList.Add(a);

            var clock = Stopwatch.StartNew();
            using var p = Process.Start(psi)!;
            var observer = ChildStartedObserver.Value;
            if (observer != null)
            {
                Log.Info($"ffmpeg [{label}]: pid {p.Id} reported to the test observer (issue #151)");
                observer(p);
            }
            // Issues #189/#248: stderr is drained on a dedicated thread, not with BeginErrorReadLine,
            // whose Windows reads block a pool thread and make WaitForExit() wait on the pool (see
            // ChildPipeReader). The lock is for the watchdog's failure message, read while it runs.
            var err = new StringBuilder();
            var stderr = ChildPipeReader.Start(p.StandardError, line => { lock (err) err.AppendLine(line); }, $"ffmpeg [{label}] stderr");

            if (stallTimeout == null)
            {
                p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                stderr.Join();
            }
            else
            {
                // Issue #128: a watched (post-processing) child must not outlive this process. On
                // Windows the kill-on-close job ends it the moment AgentEyes ends, however it ends;
                // on every platform the registry lets the next start reap it if that did not happen.
                if (OperatingSystem.IsWindows()) TieToLifetime(p, label);
                FfmpegChildRegistry.Register(p, label);
                try
                {
                    WaitWatched(p, label, stallTimeout.Value, clock, err, stderr);
                }
                finally
                {
                    FfmpegChildRegistry.Unregister(p.Id);
                }
            }

            if (p.ExitCode != 0)
            {
                string tail = Tail(err.ToString(), 600);
                Log.Error($"ffmpeg [{label}] failed (exit {p.ExitCode}). {tail}");
                throw new UsageException($"ffmpeg failed during {label} (exit {p.ExitCode}). {tail}");
            }
            Log.Info($"ffmpeg [{label}] ok");
        }

        /// <summary>
        /// Wait for <paramref name="p"/> while feeding its progress lines to a watchdog; on a stall,
        /// kill the whole process tree and throw. Never returns while ffmpeg is hung.
        /// </summary>
        private static void WaitWatched(Process p, string label, TimeSpan stallTimeout, Stopwatch clock, StringBuilder err,
                                        ChildPipeReader stderr)
        {
            var dog = new FfmpegProgressWatchdog(stallTimeout, clock.Elapsed);
            var gate = new object();
            // The progress feed on its own thread too (#189): a pool-hosted feed that gets no thread
            // looks to the watchdog exactly like a frozen ffmpeg.
            var progress = ChildPipeReader.Start(p.StandardOutput, line => { lock (gate) dog.Observe(line, clock.Elapsed); },
                                                 $"ffmpeg [{label}] progress");

            int pollMs = (int)(WatchdogPollIntervalOverride.Value ?? WatchdogPollInterval).TotalMilliseconds;
            while (!p.WaitForExit(pollMs))
            {
                bool stalled;
                double? outSec;
                TimeSpan frozen;
                lock (gate)
                {
                    stalled = dog.IsStalled(clock.Elapsed);
                    outSec = dog.OutputSeconds;
                    frozen = dog.FrozenFor(clock.Elapsed);
                }
                if (!stalled) continue;

                string at = outSec == null ? "before any output" : $"at {outSec.Value:F1}s of output";
                string msg = $"ffmpeg stalled during {label}: output stopped advancing {at} for " +
                             $"{frozen.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}s (limit {stallTimeout.TotalSeconds:F0}s) after " +
                             $"{clock.Elapsed.TotalSeconds:F0}s - process killed";
                string tail;
                lock (err) tail = Tail(err.ToString(), 600);
                Log.Error($"ffmpeg [{label}] {msg}. {tail}");
                p.Kill(entireProcessTree: true);
                p.WaitForExit();
                progress.Join();
                stderr.Join();
                throw new UsageException(msg);
            }
            p.WaitForExit();
            progress.Join();   // every progress and stderr line delivered before the exit code is judged
            stderr.Join();
        }

        /// <summary>
        /// Issue #128 round two (D6, found by the #136 seat on Windows CI): tie a watched child to
        /// AgentEyes' lifetime WITHOUT letting the plumbing replace ffmpeg's own error. Assigning an
        /// ALREADY-EXITED process to a job object fails, so an ffmpeg that failed within
        /// milliseconds used to surface as "could not tie ffmpeg (pid N) to AgentEyes' lifetime"
        /// instead of the error ffmpeg printed. If the child has exited there is nothing left that
        /// could outlive us: the tie is moot, and the caller goes on to report ffmpeg's exit code
        /// and stderr. If the child is still ALIVE and cannot be tied, that is a real failure: the
        /// child is killed (it must not run untied) and the tie error is thrown.
        /// </summary>
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        internal static void TieToLifetime(Process p, string label)
        {
            try
            {
                AgentEyes.AlwaysOn.KillOnCloseJob.Assign(p);
            }
            catch (System.ComponentModel.Win32Exception ex) when (p.HasExited)
            {
                Log.Info($"ffmpeg [{label}] exited (code {p.ExitCode}) before it could be tied to AgentEyes' lifetime " +
                         $"({ex.Message}) - nothing left to tie; its own result is reported");
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Log.Error($"ffmpeg [{label}] could not be tied to AgentEyes' lifetime and is still running - killing it", ex);
                p.Kill(entireProcessTree: true);
                throw;
            }
        }

        private static string Tail(string s, int n) =>
            s.Length <= n ? s : "..." + s.Substring(s.Length - n);
    }
}
