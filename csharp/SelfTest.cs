using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace HistoryGone
{
    /// <summary>
    /// Read-only self-check, run as `HistoryGone.exe --selftest`.
    ///
    /// The compound-file reader and the COM interop are the two parts that
    /// could silently break in a compiled build, so this exercises both against
    /// the machine's real jump lists and prints what it found. Nothing is
    /// deleted: the cleanup runs in dry-run mode.
    /// </summary>
    internal static class SelfTest
    {
        public static int Run()
        {
            AttachConsole(-1);   // write into whatever console launched us
            int failures = 0;

            Console.WriteLine("recent dir: " + Cleaner.RecentDir());

            string auto = Path.Combine(Cleaner.RecentDir(), Cleaner.AutoDir);
            if (Directory.Exists(auto))
            {
                Console.WriteLine();
                Console.WriteLine("--- jump lists ---");
                foreach (string file in Directory.GetFiles(auto, "*.automaticDestinations-ms"))
                {
                    int pinned = JumpList.PinnedEntryCount(file);
                    Console.WriteLine("  " + Path.GetFileName(file) + "  pinned=" +
                                      (pinned < 0 ? "unreadable" : pinned.ToString()));
                }

                string explorer = Path.Combine(auto, JumpList.ExplorerJumpList);
                if (File.Exists(explorer))
                {
                    Console.WriteLine();
                    Console.WriteLine("--- explorer pins ---");
                    var paths = new List<string>(JumpList.PinnedPaths(explorer));
                    paths.Sort(StringComparer.Ordinal);
                    foreach (string path in paths) Console.WriteLine("  " + path);

                    int count = JumpList.PinnedEntryCount(explorer);
                    if (count > 0 && paths.Count != count)
                    {
                        Console.WriteLine("  MISMATCH: counted " + count + " pins but resolved " +
                                          paths.Count + " paths");
                        failures++;
                    }
                    foreach (string path in paths)
                    {
                        if (path.StartsWith("knownfolder:", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.WriteLine("  UNRESOLVED: " + path);
                            failures++;
                        }
                    }
                }
            }

            Console.WriteLine();
            Console.WriteLine("--- dry run on a worker thread ---");
            CleanResult result = default(CleanResult);
            Exception failure = null;
            var worker = new Thread(delegate ()
            {
                try
                {
                    result = Cleaner.Clean(JumpMode.KeepPinned, true, Console.WriteLine);
                }
                catch (Exception error)
                {
                    failure = error;
                }
            });
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            worker.Join();

            if (failure != null)
            {
                Console.WriteLine("dry run threw: " + failure);
                failures++;
            }
            else
            {
                Console.WriteLine();
                Console.WriteLine("result: removed=" + result.Removed + " skipped=" +
                                  result.Skipped + " kept=" + result.Kept +
                                  " entries=" + result.Entries);
            }

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "SELFTEST OK" : "SELFTEST FAILED: " + failures);
            return failures == 0 ? 0 : 1;
        }

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);
    }
}
