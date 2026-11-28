using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AgentEyes.Housekeeping
{
    /// <summary>
    /// The real location of a folder, for the capture cleanup's protected-folder check (issue #235,
    /// Review Gate on PR #236): a junction, symbolic link, 8.3 short name or other alias that leads to
    /// the Windows Screenshots folder IS that folder, and comparing spellings would miss it.
    ///
    /// On Windows the folder is opened and the shell is asked for its final path
    /// (GetFinalPathNameByHandle), which resolves every link on the way. Elsewhere the path is walked
    /// component by component and EVERY symbolic link is followed to its end, ancestors included
    /// (issue #244). A folder that does not exist has no files to delete, so its full path stands for
    /// it. A folder that exists but cannot be resolved returns null and the caller refuses it.
    /// </summary>
    internal static class FolderIdentity
    {
        /// <summary>
        /// How many symbolic links one path may lead through before the walk gives up (issue #244).
        /// A folder that really exists resolves inside the operating system's own ceiling
        /// (MAXSYMLINKS: 32 on macOS and Linux), so no legitimate path reaches this one; it is here
        /// so a path that leads through itself ends in a stated error instead of walking for ever.
        /// </summary>
        internal const int MaxLinksFollowed = 64;

        /// <summary>The folder's final path, or null with <paramref name="error"/> saying why.</summary>
        public static string? Resolve(string path, out string? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "empty path";
                Log.Warn("[FolderIdentity] Resolve FAILED: empty path");
                return null;
            }

            Log.Info($"[FolderIdentity] Resolve: path={path}");

            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
            if (!Directory.Exists(full))
            {
                Log.Info($"[FolderIdentity] Resolve: {full} does not exist, so its full path stands for it");
                return full;
            }

#if WINDOWS
            using var handle = CreateFile(full, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                error = $"could not open it (win32 error {Marshal.GetLastWin32Error()})";
                Log.Warn($"[FolderIdentity] Resolve FAILED for {full}: {error}");
                return null;
            }

            var buffer = new char[1024];
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length >= buffer.Length)
            {
                error = $"could not read its final path (win32 error {Marshal.GetLastWin32Error()})";
                Log.Warn($"[FolderIdentity] Resolve FAILED for {full}: {error}");
                return null;
            }

            string final = new string(buffer, 0, (int)length);
            if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) final = @"\\" + final.Substring(8);
            else if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final.Substring(4);
            final = Path.TrimEndingDirectorySeparator(final);
            Log.Info($"[FolderIdentity] Resolve: {full} -> {final}");
            return final;
#else
            try
            {
                string? resolved = FollowEveryLink(full, out error);
                if (resolved is null)
                {
                    Log.Warn($"[FolderIdentity] Resolve FAILED for {full}: {error}");
                    return null;
                }
                Log.Info($"[FolderIdentity] Resolve: {full} -> {resolved}");
                return resolved;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Error($"[FolderIdentity] Resolve FAILED for {full}", ex);
                return null;
            }
#endif
        }

#if !WINDOWS
        /// <summary>
        /// The real folder <paramref name="full"/> names, with every symbolic link on the way
        /// followed - ancestors included. Null with <paramref name="error"/> set when the path leads
        /// through more than <see cref="MaxLinksFollowed"/> links, or a link names no full path.
        ///
        /// Walking the components once and substituting each link's target is NOT enough, and that
        /// was the defect behind issue #244. A link's target can itself sit under symlinked
        /// ancestors - /var -&gt; private/var and /tmp -&gt; private/tmp exist on every Mac - so a link
        /// whose target is spelt /var/folders/.../Shots was taken as the answer with the /var left
        /// unresolved, while the same folder reached directly resolved to /private/var/... . One
        /// folder, two identities: the protected-folder check compared one against the other, found
        /// them different, and failed OPEN on the folder it exists to protect.
        ///
        /// So every substitution RESTARTS the walk. The target's own components are walked from the
        /// root again, carrying whatever part of the original path had not been reached yet, and the
        /// result is link-free however deep the links nest. Each link followed costs one of
        /// <see cref="MaxLinksFollowed"/>.
        ///
        /// Internal rather than private so the link ceiling can be tested at all: a path that leads
        /// through itself never reaches <see cref="Resolve"/>'s walk, because the operating system
        /// cannot resolve it and <c>Directory.Exists</c> is false before the walk begins. The guard
        /// is still here for the case the operating system would resolve and we would not, and a
        /// guard with no test is a guard nobody has seen work.
        /// </summary>
        internal static string? FollowEveryLink(string full, out string? error)
        {
            error = null;
            string root = RootOf(full);
            var parts = new List<string>(Components(full, root));
            string current = root;
            int followed = 0;

            for (int i = 0; i < parts.Count; i++)
            {
                string part = parts[i];
                if (part == ".") continue;
                if (part == "..")
                {
                    // current is already link-free, so its parent directory IS the real parent -
                    // which is why ".." is handled here and not collapsed textually beforehand.
                    string? up = Path.GetDirectoryName(current);
                    current = string.IsNullOrEmpty(up) ? root : Path.TrimEndingDirectorySeparator(up);
                    continue;
                }

                current = Path.Combine(current, part);
                FileSystemInfo? target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: false);
                if (target is null) continue;

                if (++followed > MaxLinksFollowed)
                {
                    error = $"more than {MaxLinksFollowed} symbolic links were followed from {full}, "
                          + $"the last of them at {current}; the path leads through itself";
                    return null;
                }

                string targetPath = target.FullName;
                if (!Path.IsPathRooted(targetPath))
                {
                    error = $"the symbolic link {current} leads to {targetPath}, which is not a full path";
                    return null;
                }

                // Restart from the substituted target, carrying the part of the original path that
                // has not been walked yet. i = -1 so the loop's own i++ lands on the first component.
                List<string> tail = parts.GetRange(i + 1, parts.Count - i - 1);
                root = RootOf(targetPath);
                parts = new List<string>(Components(targetPath, root));
                parts.AddRange(tail);
                current = root;
                i = -1;
            }

            return Path.TrimEndingDirectorySeparator(current);
        }

        /// <summary>The path's root ("/" on macOS and Linux), never empty.</summary>
        private static string RootOf(string full)
        {
            string? root = Path.GetPathRoot(full);
            return string.IsNullOrEmpty(root) ? Path.DirectorySeparatorChar.ToString() : root;
        }

        /// <summary>The path's components below <paramref name="root"/>, empties dropped.</summary>
        private static string[] Components(string full, string root) =>
            full.Substring(root.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
#endif

#if WINDOWS
        private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
            string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(
            Microsoft.Win32.SafeHandles.SafeFileHandle handle, [Out] char[] path, uint size, uint flags);
#endif
    }
}
