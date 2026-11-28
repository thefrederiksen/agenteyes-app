using System;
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
    /// (GetFinalPathNameByHandle), which resolves every link on the way. Elsewhere every link in the
    /// path is followed. A folder that does not exist has no files to delete, so its full path stands
    /// for it. A folder that exists but cannot be resolved returns null and the caller refuses it.
    /// </summary>
    internal static class FolderIdentity
    {
        /// <summary>The folder's final path, or null with <paramref name="error"/> saying why.</summary>
        public static string? Resolve(string path, out string? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "empty path";
                return null;
            }

            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
            if (!Directory.Exists(full)) return full;

#if WINDOWS
            using var handle = CreateFile(full, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                error = $"could not open it (win32 error {Marshal.GetLastWin32Error()})";
                return null;
            }

            var buffer = new char[1024];
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length >= buffer.Length)
            {
                error = $"could not read its final path (win32 error {Marshal.GetLastWin32Error()})";
                return null;
            }

            string final = new string(buffer, 0, (int)length);
            if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) final = @"\\" + final.Substring(8);
            else if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final.Substring(4);
            return Path.TrimEndingDirectorySeparator(final);
#else
            try
            {
                // Follow links component by component from the root down.
                string current = Path.GetPathRoot(full) ?? "/";
                foreach (string part in full.Substring(current.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, part);
                    var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                    if (target != null) current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName));
                }
                return current;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
#endif
        }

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
