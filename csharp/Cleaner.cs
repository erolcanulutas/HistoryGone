using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace HistoryGone
{
    internal enum JumpMode
    {
        KeepPinned,  // clear recents, never drop a pinned item
        All,         // clear everything, pinned items included
        Skip         // don't touch jump lists at all
    }

    internal struct CleanResult
    {
        public int Removed;   // files deleted
        public int Skipped;   // tried to delete, file was locked
        public int Kept;      // files deliberately left alone (hold pinned items)
        public int Entries;   // individual jump-list entries dropped from kept files
    }

    /// <summary>
    /// The cleanup itself. No UI in here, so it can be driven from a worker
    /// thread or exercised on its own.
    /// </summary>
    internal static class Cleaner
    {
        public const string AutoDir = "AutomaticDestinations";
        public const string CustomDir = "CustomDestinations";

        // Not history - desktop.ini holds the folder's view settings.
        private static readonly HashSet<string> ProtectedNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "desktop.ini" };

        public static string RecentDir()
        {
            // %APPDATA% first so the test harness can redirect it at a temp
            // folder; SHGetFolderPath is the fallback if it isn't set.
            string appData = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(appData))
                appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, @"Microsoft\Windows\Recent");
        }

        public static List<string> TargetFolders(JumpMode mode)
        {
            string root = RecentDir();
            var folders = new List<string> { root };
            if (mode != JumpMode.Skip)
            {
                folders.Add(Path.Combine(root, AutoDir));
                folders.Add(Path.Combine(root, CustomDir));
            }
            return folders;
        }

        private static List<string> FilesIn(string folder)
        {
            var files = new List<string>();
            foreach (string file in Directory.GetFiles(folder))
            {
                if (!ProtectedNames.Contains(Path.GetFileName(file)))
                    files.Add(file);
            }
            return files;
        }

        public static CleanResult Clean(JumpMode mode, bool dryRun, Action<string> log)
        {
            var result = new CleanResult();

            foreach (string folder in TargetFolders(mode))
            {
                if (!Directory.Exists(folder))
                {
                    log("Skipping (not found): " + folder);
                    continue;
                }

                List<string> files;
                try
                {
                    files = FilesIn(folder);
                }
                catch (Exception error)
                {
                    log("Can't list " + folder + ": " + error.Message);
                    continue;
                }

                if (files.Count == 0)
                {
                    log("Already empty: " + folder);
                    continue;
                }

                string folderName = Path.GetFileName(folder);
                bool isJumpList = folderName == AutoDir || folderName == CustomDir;
                bool protectPins = isJumpList && mode == JumpMode.KeepPinned;

                log(Environment.NewLine + folder + "  (" + files.Count + " item(s))");

                // CustomDestinations isn't a compound file, so pins can't be
                // read out of it. Keeping pins means leaving it alone.
                if (protectPins && folderName == CustomDir)
                {
                    foreach (string file in files)
                    {
                        log("  kept (pins can't be verified here): " + Path.GetFileName(file));
                        result.Kept++;
                    }
                    continue;
                }

                foreach (string file in files)
                {
                    string name = Path.GetFileName(file);

                    if (protectPins)
                    {
                        int pinned = JumpList.PinnedEntryCount(file);
                        if (pinned < 0)
                        {
                            log("  kept (unreadable, not risking pins): " + name);
                            result.Kept++;
                            continue;
                        }
                        if (pinned > 0)
                        {
                            result.Entries += ThinPinnedFile(file, dryRun, log);
                            result.Kept++;
                            continue;
                        }
                    }

                    if (dryRun)
                    {
                        log("  would remove: " + name);
                        continue;
                    }

                    try
                    {
                        File.Delete(file);
                        result.Removed++;
                    }
                    catch (Exception)
                    {
                        // Jump-list files are often locked while Explorer runs.
                        log("  in use, skipped: " + name);
                        result.Skipped++;
                    }
                }
            }

            return result;
        }

        /// <summary>Drops the unpinned entries from a pin-bearing jump list.</summary>
        private static int ThinPinnedFile(string path, bool dryRun, Action<string> log)
        {
            string name = Path.GetFileName(path);
            string appId = JumpList.AppIdFor(name);
            if (appId == null)
            {
                log("  kept whole (unknown app, can't clear its history): " + name);
                return 0;
            }

            HashSet<string> pinned = JumpList.PinnedPaths(path);
            if (pinned.Count == 0)
            {
                log("  kept whole (couldn't read its pins): " + name);
                return 0;
            }

            List<string> removed, kept;
            try
            {
                JumpList.RemoveUnpinned(appId, pinned, dryRun, out removed, out kept);
            }
            catch (Exception error)
            {
                log("  kept whole (shell API failed: " + error.Message + "): " + name);
                return 0;
            }

            log("  " + name + ": " + (dryRun ? "would clear " : "cleared ") +
                removed.Count + " history entry(ies), kept " + kept.Count + " pinned");
            foreach (string entry in removed)
                log("      " + (dryRun ? "would remove: " : "removed: ") + entry);
            foreach (string entry in kept)
                log("      pinned, kept: " + entry);
            return removed.Count;
        }

        public static void RestartExplorer()
        {
            var kill = new ProcessStartInfo("taskkill", "/f /im explorer.exe");
            kill.CreateNoWindow = true;
            kill.UseShellExecute = false;
            using (Process process = Process.Start(kill))
            {
                if (process != null) process.WaitForExit(10000);
            }

            var start = new ProcessStartInfo("explorer.exe");
            start.UseShellExecute = true;
            Process.Start(start);
        }
    }
}
