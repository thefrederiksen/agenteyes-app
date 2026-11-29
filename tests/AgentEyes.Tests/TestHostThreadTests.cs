using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Xunit;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Issues #189 and #248: the test host starved its own thread pool on the Windows opt-in run
    /// because two things parked BLOCKING work on pool threads - xunit's default ("conservative")
    /// algorithm ran every test body on one, and every ffmpeg run read its pipes through
    /// Process.BeginErrorReadLine / BeginOutputReadLine, which on Windows is a blocking ReadFile on a
    /// pool thread plus a WaitForExit() that waits on the pool for it. These tests pin both fixes
    /// deterministically; the measurement that found them is in docs/cencon/proof/flaky-248-189/.
    /// </summary>
    public sealed class TestHostThreadTests
    {
        [Fact]
        public void TestBody_RunsOnXunitsOwnThread_NotOnTheThreadPool()
        {
            // xunit.runner.json sets parallelAlgorithm=aggressive, which runs test bodies on xunit's
            // own threads. Without it (the 2.9 default) this body runs on ".NET TP Worker".
            Assert.False(Thread.CurrentThread.IsThreadPoolThread,
                $"this test body runs on a pool thread ('{Thread.CurrentThread.Name}') - xunit.runner.json's " +
                "parallelAlgorithm=aggressive is not in effect, so every blocking test holds a pool thread again (#189)");
        }

        [Fact]
        public void ChildPipeReader_DeliversEveryLineInOrder_OnAThreadThatIsNotFromThePool()
        {
            var lines = new List<string>();
            var onPool = new List<bool>();
            var reader = ChildPipeReader.Start(new StringReader("one\ntwo\n\nfour"), line =>
            {
                lines.Add(line);
                onPool.Add(Thread.CurrentThread.IsThreadPoolThread);
            }, "test");

            reader.Join();

            Assert.Equal(new[] { "one", "two", "", "four" }, lines);
            Assert.All(onPool, p => Assert.False(p, "a line was delivered on a pool thread"));
        }

        [Fact]
        public void ChildPipeReader_SourceFails_JoinRethrowsTheFailure()
        {
            var reader = ChildPipeReader.Start(new FailingReader(), _ => { }, "test failing");

            var ex = Assert.Throws<IOException>(() => reader.Join());

            Assert.Contains("test failing", ex.Message);
            Assert.IsType<InvalidOperationException>(ex.InnerException);
        }

        [Fact]
        public void FfmpegRunPaths_ReadNoPipeThroughThePool()
        {
            // Fail closed: the scan must first find the dedicated reader in the runner, or a renamed
            // method would let the "no offenders" half below pass by looking at nothing.
            var starts = CompiledCode.CallSites(CompiledCode.CoreAssembly,
                callee => callee == "AgentEyes.ChildPipeReader::Start");
            Assert.Contains(starts, s => s.Method.StartsWith("AgentEyes.Video.Ffmpeg::RunCore", StringComparison.Ordinal));
            Assert.Contains(starts, s => s.Method.StartsWith("AgentEyes.Video.Ffmpeg::WaitWatched", StringComparison.Ordinal));
            Assert.Contains(starts, s => s.Method.StartsWith("AgentEyes.Audio.MicMeasure::RunAstats", StringComparison.Ordinal));

            var poolReads = CompiledCode.CallSites(CompiledCode.CoreAssembly,
                    callee => callee == "System.Diagnostics.Process::BeginErrorReadLine"
                              || callee == "System.Diagnostics.Process::BeginOutputReadLine")
                .Where(s => s.Method.StartsWith("AgentEyes.Video.Ffmpeg::", StringComparison.Ordinal)
                            || s.Method.StartsWith("AgentEyes.Audio.MicMeasure::", StringComparison.Ordinal))
                .ToList();
            Assert.True(poolReads.Count == 0,
                "an ffmpeg run reads its pipes through the pool again: " + string.Join(", ", poolReads.Select(s => s.Method + " -> " + s.Callee)));
        }

        private sealed class FailingReader : TextReader
        {
            public override string? ReadLine() => throw new InvalidOperationException("the pipe broke");
        }
    }
}
