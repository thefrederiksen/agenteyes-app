using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AgentEyes
{
    /// <summary>One file a recordings move carries, by its path relative to the old root.</summary>
    internal sealed record RecordingsMoveFile(string RelativePath, long Size);

    /// <summary>What a recordings move would do, measured before it starts.</summary>
    internal sealed class RecordingsMovePlan
    {
        public string From { get; init; } = "";
        public string To { get; init; } = "";
        public IReadOnlyList<RecordingsMoveFile> Files { get; init; } = Array.Empty<RecordingsMoveFile>();

        /// <summary>Bytes under the old root.</summary>
        public long TotalBytes { get; init; }

        /// <summary>Bytes that still have to be copied: files this move has not already copied and verified.</summary>
        public long BytesToCopy { get; init; }

        /// <summary>
        /// Relative paths where the new folder ALREADY holds a file this move did not write. The move
        /// refuses them rather than overwrite the file there, or trust it as a copy and delete the
        /// original (a same-size stranger is not a copy). Also what a target that is a link to the
        /// current folder looks like: every file is "already there" and none of them is ours.
        /// </summary>
        public IReadOnlyList<string> Conflicts { get; init; } = Array.Empty<string>();

        public int FileCount => Files.Count;
    }

    /// <summary>Where a running move is, for the progress window.</summary>
    internal sealed class RecordingsMoveProgress
    {
        /// <summary>"copying" | "deleting".</summary>
        public string Phase { get; init; } = "copying";
        public int FilesDone { get; init; }
        public int FileCount { get; init; }
        public long BytesDone { get; init; }
        public long TotalBytes { get; init; }
        public string? CurrentFile { get; init; }
    }

    /// <summary>How a move that reached its end went.</summary>
    internal sealed class RecordingsMoveResult
    {
        public int Copied { get; init; }

        /// <summary>Files already in the new folder with the same size (a resumed move).</summary>
        public int AlreadyPresent { get; init; }

        public int DeletedFromOld { get; init; }

        /// <summary>Old-folder files that were NOT deleted (locked, or changed after they were copied).</summary>
        public IReadOnlyList<string> Leftovers { get; init; } = Array.Empty<string>();

        /// <summary>True when the old root folder itself was removed (it was empty at the end).</summary>
        public bool OldRootRemoved { get; init; }
    }

    /// <summary>A move that stopped before switching the folder. Nothing was deleted from the old folder.</summary>
    internal sealed class RecordingsMoveException : Exception
    {
        public RecordingsMoveException(string message) : base(message) { }
    }

    /// <summary>Copies one file, reporting bytes as they go. A seam so a test can force a short copy.</summary>
    internal delegate Task RecordingsFileCopier(string source, string destination, Action<long> bytesCopied, CancellationToken ct);

    /// <summary>
    /// Moves every file under the old recordings root to the same relative path under a new root
    /// (issue #264). The owner's rule, decision 1: COPY, VERIFY, THEN DELETE.
    ///
    ///   1. Copy each file (to a ".aemove-part" name, renamed into place once complete). A file already
    ///      in the new folder with the same size is not copied again - that is what makes a cancelled
    ///      or failed move resumable by simply running it again.
    ///   2. Verify every file by size. Any failure (a copy error, a size mismatch) stops the move
    ///      BEFORE the switch: the setting is unchanged and nothing is deleted.
    ///   3. Switch the setting (the caller's <c>commit</c>) - only now, with every file verified.
    ///   4. Delete the old files and the empty old folders. A file that cannot be deleted, or that
    ///      changed after it was copied, is left in place and listed as a leftover.
    ///
    /// Verification is a byte-size match per file (assumption A2), not a hash.
    /// </summary>
    internal static class RecordingsMover
    {
        /// <summary>The suffix of a file still being copied.</summary>
        public const string PartSuffix = ".aemove-part";

        /// <summary>
        /// The move journal, in the NEW root: one line per file this move copied and verified. Only a
        /// journaled file (at its journaled size) is trusted as already copied when a cancelled or failed
        /// move is run again - any other file found in the new folder is a conflict. Deleted once the
        /// move completes.
        /// </summary>
        public const string JournalName = ".agenteyes-move-journal.txt";

        private const int BufferSize = 1024 * 1024;

        private static StringComparison PathComparison =>
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        // ---- pure checks -------------------------------------------------------------------------

        /// <summary>True when the two paths name the same folder.</summary>
        public static bool SameFolder(string a, string b) =>
            string.Equals(RecordingsFolderSetting.Normalize(a), RecordingsFolderSetting.Normalize(b), PathComparison);

        /// <summary>True when <paramref name="inner"/> is strictly inside <paramref name="outer"/>.</summary>
        public static bool IsInside(string inner, string outer)
        {
            string i = RecordingsFolderSetting.Normalize(inner);
            string o = RecordingsFolderSetting.Normalize(outer);
            if (string.Equals(i, o, PathComparison)) return false;
            string prefix = o.EndsWith(Path.DirectorySeparatorChar) ? o : o + Path.DirectorySeparatorChar;
            return i.StartsWith(prefix, PathComparison);
        }

        /// <summary>
        /// The refusal for a target nested with the current root, or null. Pure. A target inside the
        /// current root would copy the recordings into themselves; a current root inside the target
        /// would leave the new root holding the old one.
        /// </summary>
        public static string? NestingRefusal(string from, string to)
        {
            if (IsInside(to, from))
                return $"The folder {RecordingsFolderSetting.Normalize(to)} is inside the current recordings folder "
                     + $"{RecordingsFolderSetting.Normalize(from)}. Choose a folder outside it.";
            if (IsInside(from, to))
                return $"The current recordings folder {RecordingsFolderSetting.Normalize(from)} is inside "
                     + $"{RecordingsFolderSetting.Normalize(to)}. Choose a folder that does not contain the current one.";
            return null;
        }

        /// <summary>The refusal for too little free space, or null. Pure.</summary>
        public static string? SpaceRefusal(long bytesNeeded, long bytesFree)
        {
            if (bytesNeeded <= bytesFree) return null;
            return $"Not enough free space on the new folder's drive: the move needs {Gb(bytesNeeded)} and "
                 + $"{Gb(bytesFree)} is free. Free up space there, or choose another folder.";
        }

        /// <summary>Bytes as "1.23 GB". Pure.</summary>
        public static string Gb(long bytes) =>
            (bytes / 1024.0 / 1024.0 / 1024.0).ToString("N2", CultureInfo.InvariantCulture) + " GB";

        // ---- measurements ------------------------------------------------------------------------

        /// <summary>
        /// Measure a move: every file under <paramref name="from"/> and how many bytes still have to be
        /// copied to <paramref name="to"/>. A missing old root is an empty plan.
        /// </summary>
        public static RecordingsMovePlan Plan(string from, string to)
        {
            Log.Info($"[RecordingsMover] Plan: {from} -> {to}");
            string f = RecordingsFolderSetting.Normalize(from);
            string t = RecordingsFolderSetting.Normalize(to);
            var files = new List<RecordingsMoveFile>();
            var conflicts = new List<string>();
            long total = 0, toCopy = 0;
            var journal = ReadJournal(t, f);
            if (Directory.Exists(f))
            {
                foreach (string path in Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(f, path);
                    if (string.Equals(rel, JournalName, PathComparison)) continue;   // another move's bookkeeping, not a recording
                    long size = new FileInfo(path).Length;
                    files.Add(new RecordingsMoveFile(rel, size));
                    total += size;
                    var dst = new FileInfo(Path.Combine(t, rel));
                    bool ours = dst.Exists && dst.Length == size && journal.TryGetValue(rel, out long j) && j == size;
                    if (ours) continue;
                    toCopy += size;
                    if (dst.Exists) conflicts.Add(rel);
                }
            }
            files.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
            conflicts.Sort(StringComparer.Ordinal);
            Log.Info($"[RecordingsMover] Plan: {files.Count} files, {total} bytes, {toCopy} bytes to copy, {conflicts.Count} conflict(s)");
            return new RecordingsMovePlan { From = f, To = t, Files = files, TotalBytes = total, BytesToCopy = toCopy, Conflicts = conflicts };
        }

        /// <summary>The number of files and bytes under a folder. A missing folder is (0, 0).</summary>
        public static (int Files, long Bytes) Measure(string folder)
        {
            Log.Info($"[RecordingsMover] Measure: {folder}");
            if (!Directory.Exists(folder)) return (0, 0);
            int count = 0;
            long bytes = 0;
            foreach (string path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                count++;
                bytes += new FileInfo(path).Length;
            }
            Log.Info($"[RecordingsMover] Measure: {folder} holds {count} files, {bytes} bytes");
            return (count, bytes);
        }

        /// <summary>Free bytes on the drive that holds <paramref name="folder"/> (or its nearest existing parent).</summary>
        public static long FreeBytes(string folder)
        {
            string? probe = RecordingsFolderSetting.Normalize(folder);
            while (probe != null && !Directory.Exists(probe)) probe = Path.GetDirectoryName(probe);
            if (probe == null) throw new DirectoryNotFoundException($"no part of {folder} exists, so its drive cannot be measured");
            long free = new DriveInfo(probe).AvailableFreeSpace;
            Log.Info($"[RecordingsMover] FreeBytes: {folder} -> {free}");
            return free;
        }

        /// <summary>The refusal for files already in the new folder that this move did not write, or null. Pure.</summary>
        public static string? ConflictRefusal(RecordingsMovePlan plan)
        {
            if (plan.Conflicts.Count == 0) return null;
            const int Shown = 5;
            string list = string.Join("; ", plan.Conflicts.Take(Shown)) + (plan.Conflicts.Count > Shown ? $"; and {plan.Conflicts.Count - Shown} more" : "");
            return $"{plan.To} already holds {plan.Conflicts.Count} file(s) at the same place as recordings being moved ({list}). "
                 + "AgentEyes will not overwrite them or delete the originals. Choose an empty folder (if the new folder is a link "
                 + "or shortcut to the current one, it is the same folder), or move those files away first.";
        }

        /// <summary>
        /// The refusal for a folder that cannot be written to, or null. Writes and deletes a probe file in
        /// the folder, or - when the folder does not exist yet - in its nearest existing parent, so merely
        /// asking never creates the chosen folder.
        /// </summary>
        public static string? WritableRefusal(string folder)
        {
            string f = RecordingsFolderSetting.Normalize(folder);
            string? existing = f;
            while (existing != null && !Directory.Exists(existing)) existing = Path.GetDirectoryName(existing);
            if (existing == null)
                return $"No part of {f} exists (is the drive connected?). Choose a folder on a drive that is there.";
            string probe = Path.Combine(existing, ".agenteyes-write-probe-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllText(probe, "probe");
                File.Delete(probe);
                Log.Info($"[RecordingsMover] WritableRefusal: {f} is writable");
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Log.Warn($"[RecordingsMover] WritableRefusal: {f} cannot be written: {ex.Message}");
                return $"AgentEyes cannot write to {f} ({ex.Message}). Choose a folder you can write to.";
            }
        }

        private static bool AlreadyThere(string target, long size)
        {
            var info = new FileInfo(target);
            return info.Exists && info.Length == size;
        }

        private static string JournalPath(string to) => Path.Combine(to, JournalName);

        /// <summary>
        /// The files a previous run of THIS move (same source) copied and verified: relative path ->
        /// size. A journal from a move out of a different folder is not this move's, and is empty here.
        /// </summary>
        private static Dictionary<string, long> ReadJournal(string to, string from)
        {
            var entries = new Dictionary<string, long>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            string path = JournalPath(to);
            if (!File.Exists(path)) return entries;
            var lines = File.ReadAllLines(path);
            if (lines.Length == 0 || !lines[0].StartsWith("from\t", StringComparison.Ordinal)
                || !SameFolder(lines[0].Substring(5), from))
            {
                Log.Info($"[RecordingsMover] ReadJournal: {path} belongs to another move; not trusted");
                return entries;
            }
            foreach (var line in lines.Skip(1))
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0 || !long.TryParse(line.AsSpan(0, tab), NumberStyles.None, CultureInfo.InvariantCulture, out long size)) continue;
                entries[line.Substring(tab + 1)] = size;
            }
            Log.Info($"[RecordingsMover] ReadJournal: {entries.Count} file(s) already copied by an earlier run of this move");
            return entries;
        }

        // ---- the move ----------------------------------------------------------------------------

        /// <summary>
        /// Run the move. <paramref name="commit"/> switches the setting and is called only once every
        /// file is verified in the new folder; if it throws, nothing is deleted. Throws
        /// <see cref="OperationCanceledException"/> on a cancel and <see cref="RecordingsMoveException"/>
        /// on a failed copy or verification - in both cases BEFORE the commit, with nothing deleted.
        /// </summary>
        public static async Task<RecordingsMoveResult> RunAsync(
            string from, string to, Action commit,
            IProgress<RecordingsMoveProgress>? progress = null,
            CancellationToken ct = default,
            RecordingsFileCopier? copier = null)
        {
            if (commit == null) throw new ArgumentNullException(nameof(commit));
            copier ??= CopyFileAsync;
            Log.Info($"[RecordingsMover] RunAsync: {from} -> {to}");

            string? nested = NestingRefusal(from, to);
            if (nested != null) throw new RecordingsMoveException(nested);
            if (SameFolder(from, to)) throw new RecordingsMoveException($"{to} is already the recordings folder.");

            var plan = Plan(from, to);
            string? conflict = ConflictRefusal(plan);
            if (conflict != null)
            {
                Log.Error($"[RecordingsMover] RunAsync: refused - {conflict}");
                throw new RecordingsMoveException(conflict);
            }
            Directory.CreateDirectory(plan.To);
            var journal = ReadJournal(plan.To, plan.From);
            string journalPath = JournalPath(plan.To);
            if (journal.Count == 0) File.WriteAllText(journalPath, "from\t" + plan.From + Environment.NewLine);

            // ---- 1. copy -------------------------------------------------------------------------
            int copied = 0, already = 0, done = 0;
            long bytesDone = 0;
            var failures = new List<string>();
            var copiedStamp = new Dictionary<string, DateTime>(StringComparer.Ordinal);

            foreach (var file in plan.Files)
            {
                ct.ThrowIfCancellationRequested();
                string src = Path.Combine(plan.From, file.RelativePath);
                string dst = Path.Combine(plan.To, file.RelativePath);
                Report(progress, "copying", done, plan, bytesDone, file.RelativePath);

                if (AlreadyThere(dst, file.Size) && journal.TryGetValue(file.RelativePath, out long j) && j == file.Size)
                {
                    already++;
                    done++;
                    bytesDone += file.Size;
                    copiedStamp[file.RelativePath] = File.GetLastWriteTimeUtc(src);
                    continue;
                }

                string part = dst + PartSuffix;
                long before = bytesDone;
                try
                {
                    DateTime stamp = File.GetLastWriteTimeUtc(src);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    await copier(src, part, n => Report(progress, "copying", done, plan, before + n, file.RelativePath), ct).ConfigureAwait(false);
                    File.Move(part, dst, overwrite: true);

                    long actual = new FileInfo(dst).Length;
                    if (actual != file.Size)
                    {
                        Log.Error($"[RecordingsMover] RunAsync: size mismatch on {src}: copied {actual} bytes to {dst}, expected {file.Size}");
                        failures.Add($"{file.RelativePath} (size mismatch: {actual} of {file.Size} bytes)");
                        File.Delete(dst);   // a short copy must never look like a recording
                    }
                    else
                    {
                        copied++;
                        copiedStamp[file.RelativePath] = stamp;
                        File.AppendAllText(journalPath, file.Size.ToString(CultureInfo.InvariantCulture) + "\t" + file.RelativePath + Environment.NewLine);
                    }
                }
                catch (OperationCanceledException)
                {
                    TryDelete(part);
                    Log.Info($"[RecordingsMover] RunAsync: cancelled while copying {file.RelativePath}; nothing was deleted, the setting is unchanged");
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TryDelete(part);
                    Log.Error($"[RecordingsMover] RunAsync: copy FAILED for {src} -> {dst}: {ex.Message}");
                    failures.Add($"{file.RelativePath} ({ex.Message})");
                }
                done++;
                bytesDone = before + file.Size;
            }

            if (failures.Count > 0)
                throw new RecordingsMoveException(FailureMessage(failures, plan.From));

            // ---- 2. verify every file before anything is switched or deleted ----------------------
            ct.ThrowIfCancellationRequested();
            var unverified = plan.Files.Where(f => !AlreadyThere(Path.Combine(plan.To, f.RelativePath), f.Size))
                .Select(f => f.RelativePath).ToList();
            if (unverified.Count > 0)
            {
                foreach (var rel in unverified) Log.Error($"[RecordingsMover] RunAsync: verify FAILED for {Path.Combine(plan.To, rel)}");
                throw new RecordingsMoveException(FailureMessage(unverified.Select(r => r + " (not in the new folder at its size)").ToList(), plan.From));
            }
            Log.Info($"[RecordingsMover] RunAsync: all {plan.FileCount} files verified in {plan.To} ({copied} copied, {already} already there)");

            // ---- 3. switch ------------------------------------------------------------------------
            commit();
            Log.Info($"[RecordingsMover] RunAsync: setting switched to {plan.To}; deleting the old copies");

            // ---- 4. delete the old copies (not cancellable: the switch has happened) ---------------
            int deleted = 0, delDone = 0;
            var leftovers = new List<string>();
            foreach (var file in plan.Files)
            {
                string src = Path.Combine(plan.From, file.RelativePath);
                Report(progress, "deleting", delDone++, plan, plan.TotalBytes, file.RelativePath);
                try
                {
                    var info = new FileInfo(src);
                    if (!info.Exists) continue;
                    if (info.Length != file.Size
                        || (copiedStamp.TryGetValue(file.RelativePath, out var stamp) && info.LastWriteTimeUtc != stamp))
                    {
                        Log.Warn($"[RecordingsMover] RunAsync: {src} changed after it was copied - kept in the old folder");
                        leftovers.Add(src);
                        continue;
                    }
                    File.Delete(src);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"[RecordingsMover] RunAsync: could not delete {src}: {ex.Message} - kept in the old folder");
                    leftovers.Add(src);
                }
            }

            // The switch has happened and the old copies are gone: from here on a failure is a WARNING
            // with a leftover, never an exception - throwing now would report a finished move as "not
            // moved" while the files already live in the new folder (Review on PR for #264).
            try
            {
                // Every file still in the old folder after the delete loop is a leftover, and is listed.
                // Files that appeared after the plan was made are not ours to delete. A PLANNED path
                // that exists again after its delete (or after it was found gone) was rewritten by a
                // writer the move did not exclude - its newest content is only in the old folder, so
                // it is reported, never treated as "ours" and passed over in silence (issue #264, QA
                // round 3). A planned file the delete loop already kept is listed once, not twice.
                if (Directory.Exists(plan.From))
                {
                    var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                    var planned = new HashSet<string>(plan.Files.Select(f => f.RelativePath), comparer);
                    var alreadyKept = new HashSet<string>(leftovers, comparer);
                    foreach (string path in Directory.EnumerateFiles(plan.From, "*", SearchOption.AllDirectories))
                    {
                        if (alreadyKept.Contains(path)) continue;
                        if (planned.Contains(Path.GetRelativePath(plan.From, path)))
                            Log.Warn($"[RecordingsMover] RunAsync: {path} was written again in the old folder after its delete - kept in the old folder");
                        else
                            Log.Warn($"[RecordingsMover] RunAsync: {path} appeared during the move - kept in the old folder");
                        leftovers.Add(path);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"[RecordingsMover] RunAsync: the old folder {plan.From} could not be scanned for late files: {ex.Message}");
                leftovers.Add($"{plan.From} (could not be scanned: {ex.Message})");
            }
            TryDelete(journalPath);

            bool rootRemoved = RemoveEmptyFolders(plan.From);
            Report(progress, "deleting", plan.FileCount, plan, plan.TotalBytes, null);
            foreach (var l in leftovers) Log.Warn($"[RecordingsMover] RunAsync: leftover in the old folder: {l}");
            Log.Info($"[RecordingsMover] RunAsync: done - copied {copied}, already there {already}, deleted {deleted}, "
                     + $"leftovers {leftovers.Count}, old root removed={rootRemoved}");
            return new RecordingsMoveResult
            {
                Copied = copied, AlreadyPresent = already, DeletedFromOld = deleted,
                Leftovers = leftovers, OldRootRemoved = rootRemoved,
            };
        }

        /// <summary>The default copier: a streamed copy with cancellation and byte progress.</summary>
        public static async Task CopyFileAsync(string source, string destination, Action<long> bytesCopied, CancellationToken ct)
        {
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize, useAsync: true);
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
            var buffer = new byte[BufferSize];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                total += read;
                bytesCopied(total);
            }
            await output.FlushAsync(ct).ConfigureAwait(false);
        }

        private static string FailureMessage(List<string> failures, string from)
        {
            const int Shown = 5;
            string list = string.Join("; ", failures.Take(Shown)) + (failures.Count > Shown ? $"; and {failures.Count - Shown} more (see the log)" : "");
            return $"The move stopped: {failures.Count} file(s) could not be copied and verified: {list}. "
                 + $"Nothing was deleted from {from} and the recordings folder was not changed. Fix the cause and run the move again - "
                 + "files already copied are not copied twice.";
        }

        /// <summary>Remove empty folders bottom-up under (and including) <paramref name="root"/>. True when the root itself went.</summary>
        private static bool RemoveEmptyFolders(string root)
        {
            if (!Directory.Exists(root)) return true;
            List<string> dirs;
            try
            {
                dirs = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                    .OrderByDescending(d => d.Length).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"[RecordingsMover] RemoveEmptyFolders: {root} could not be listed: {ex.Message} - its folders are kept");
                return false;
            }
            dirs.Add(root);
            foreach (var d in dirs)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"[RecordingsMover] RemoveEmptyFolders: could not remove {d}: {ex.Message}");
                }
            }
            return !Directory.Exists(root);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"[RecordingsMover] could not remove the partial copy {path}: {ex.Message}");
            }
        }

        private static void Report(IProgress<RecordingsMoveProgress>? progress, string phase, int done,
            RecordingsMovePlan plan, long bytesDone, string? current)
        {
            progress?.Report(new RecordingsMoveProgress
            {
                Phase = phase, FilesDone = done, FileCount = plan.FileCount,
                BytesDone = bytesDone, TotalBytes = plan.TotalBytes, CurrentFile = current,
            });
        }
    }
}
