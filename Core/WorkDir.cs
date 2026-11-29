using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;

namespace Mp4Merger.Core
{
    /// Every intermediate file of a run lives in one folder, so a crash leaves
    /// one directory to remove rather than scattered temp files.
    public static class WorkDir
    {
        public const string Prefix = "Mp4Merger-";

        /// Names the AI upscaler used before every intermediate file moved under
        /// `Prefix`. Without this the scan never sees them and they stay in
        /// `%TEMP%` for good; two from early 2026 were still there on 2026-11-29.
        public static readonly string[] LegacyPrefixes = { "Mp4Merger_Upscale_" };

        /// Whether a name is ours at all, under either the current or an old name.
        public static bool IsOurs(string name) =>
            name.StartsWith(Prefix, StringComparison.Ordinal) || IsLegacy(name);

        /// Whether a name is one of the old upscaler folders, which record no
        /// owning process and so cannot be told apart from one still in use.
        public static bool IsLegacy(string name)
        {
            foreach (string legacy in LegacyPrefixes)
                if (name.StartsWith(legacy, StringComparison.Ordinal)) return true;
            return false;
        }

        /// Every search pattern the cleanup scan uses. The real fault on
        /// 2026-11-29 was here and not in the rules below: the scan asked only
        /// for `Mp4Merger-*`, so the old upscaler folders were never even
        /// looked at. Kept as a value so a test can pin it.
        public static string[] ScanPatterns()
        {
            var patterns = new List<string> { Prefix + "*" };
            foreach (string legacy in LegacyPrefixes) patterns.Add(legacy + "*");
            return patterns.ToArray();
        }

        /// Work folders carry the owning process ID, because more than one copy
        /// of the app can be running and one must never clear out another's
        /// folder mid-merge.
        public static string NameFor(int pid) => $"{Prefix}pid{pid}-{Guid.NewGuid():N}";

        public static int? OwnerOf(string name)
        {
            if (!name.StartsWith(Prefix + "pid", StringComparison.Ordinal)) return null;
            string rest = name.Substring(Prefix.Length + 3);
            int dash = rest.IndexOf('-');
            string digits = dash >= 0 ? rest.Substring(0, dash) : rest;
            return int.TryParse(digits, out int pid) ? pid : null;
        }

        /// Creates a fresh work folder for this process.
        public static DirectoryInfo Create()
        {
            string path = Path.Combine(Path.GetTempPath(), NameFor(Environment.ProcessId));
            return Directory.CreateDirectory(path);
        }

        /// Whether a work folder is garbage. Folders of a live process are kept;
        /// our own only when `includingOwn` (at quit). Folders from before owners
        /// were recorded are left alone unless they are a day old.
        ///
        /// `isEmpty` is asked only about the old upscaler folders, and lazily,
        /// so the common path touches no disk.
        public static bool IsStale(string name, int ownPid, bool includingOwn, TimeSpan age,
                                   Func<int, bool> isAlive, Func<bool> isEmpty)
        {
            if (!IsOurs(name)) return false;

            // An old upscaler folder records no owner, so a dead leftover and one
            // a v1.0.0 copy is filling right now look identical. Age does not
            // separate them either: the PNGs go into `frames\` *beneath* the
            // folder, and Windows leaves the parent's write time alone when a
            // child grows -- so a 30-hour upscale reads as "a day old" while it
            // is still running. Deleting it would throw away every frame pulled
            // so far, the exact loss `CLAUDE.md` warns about for a mis-fired
            // watchdog. So require it to be empty as well; the ones actually
            // found in `%TEMP%` were empty.
            if (IsLegacy(name)) return age > TimeSpan.FromDays(1) && isEmpty();

            int? owner = OwnerOf(name);
            if (owner == null) return age > TimeSpan.FromDays(1);
            if (owner.Value == ownPid) return includingOwn;
            return !isAlive(owner.Value);
        }

        private static bool LooksEmpty(string path)
        {
            try
            {
                return !Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories).Any();
            }
            catch { return false; }   // cannot tell -> keep it
        }

        /// Removes work folders nobody is using. Called at launch for what a
        /// crash or force quit left behind, and at quit including our own.
        public static void RemoveStale(bool includingOwn)
        {
            string temp = Path.GetTempPath();
            var entries = new List<string>();

            // One `try` per pattern: a failure listing the old names must not
            // throw away the current ones already collected.
            foreach (string pattern in ScanPatterns())
            {
                try { entries.AddRange(Directory.GetDirectories(temp, pattern)); }
                catch { }
            }

            int ownPid = Environment.ProcessId;
            foreach (string path in entries)
            {
                string name = Path.GetFileName(path);

                DateTime written;
                try { written = Directory.GetLastWriteTime(path); }
                catch { continue; }

                // A folder it cannot read comes back as 1601-01-01 instead of
                // throwing, which would read as four centuries old -- and age is
                // the only thing protecting a folder with no owner recorded.
                // Not knowing means leaving it alone.
                if (written.Year <= 1601) continue;

                if (IsStale(name, ownPid, includingOwn, DateTime.Now - written,
                            IsProcessAlive, () => LooksEmpty(path)))
                {
                    try { Directory.Delete(path, recursive: true); } catch { }
                }
            }
        }

        private static bool IsProcessAlive(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false; // no such process
            }
            catch
            {
                // Access denied still means the process exists.
                return true;
            }
        }
    }
}
