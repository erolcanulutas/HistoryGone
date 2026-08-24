using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HistoryGone
{
    /// <summary>
    /// Test harness for the destructive logic. Built as its own exe (see
    /// build.md), never shipped. Every test redirects %APPDATA% at a throwaway
    /// folder, so the real Recent folder is never touched.
    /// </summary>
    internal static class Tests
    {
        private static int _passed;
        private static readonly List<string> _failures = new List<string>();

        private static string _root;              // the fake %APPDATA%
        private static string _recent;            // ...\Microsoft\Windows\Recent
        private static List<string> _log;

        private static int Main()
        {
            DryRunDeletesNothing();
            RealRunRemovesLooseFiles();
            SkipModeLeavesJumpListsAlone();
            AllModeClearsJumpListsButKeepsFolders();
            DesktopIniIsNeverDeleted();
            FolderWithOnlyDesktopIniReadsAsEmpty();
            SubdirectoriesAreNeverDeleted();
            MissingFoldersHandledGracefully();
            EmptyFolderReported();
            KeepPinnedLeavesCustomDestinationsAlone();
            KeepPinnedDeletesPinFreeJumpLists();
            UnreadableJumpListIsKept();
            ShortFinalSectorIsParsed();
            ShortFinalSectorDoesNotAbortTheRun();
            ChainPastEndOfFileIsKept();
            EmptyDestListCountsAsPinFree();
            NormalizeFoldsCaseAndSeparators();
            UnknownAppKeepsWholeFile();
            DestListWalkerParsesSyntheticEntries();
            DestListWalkerRejectsTrailingGarbage();

            Console.WriteLine();
            Console.WriteLine("passed: " + _passed + ", failed: " + _failures.Count);
            foreach (string failure in _failures) Console.WriteLine("  FAIL " + failure);
            return _failures.Count == 0 ? 0 : 1;
        }

        // -- harness ---------------------------------------------------------

        private static void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "HistoryGone_test_" + Guid.NewGuid().ToString("N"));
            _recent = Path.Combine(_root, @"Microsoft\Windows\Recent");
            Directory.CreateDirectory(_recent);
            Environment.SetEnvironmentVariable("APPDATA", _root);
            _log = new List<string>();
        }

        private static void Teardown()
        {
            try { Directory.Delete(_root, true); } catch (Exception) { }
        }

        private static void Check(string name, Action body)
        {
            Setup();
            try
            {
                body();
                _passed++;
                Console.WriteLine("ok   " + name);
            }
            catch (Exception error)
            {
                _failures.Add(name + ": " + error.Message);
                Console.WriteLine("FAIL " + name + ": " + error.Message);
            }
            finally
            {
                Teardown();
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static void AssertResult(CleanResult actual, int removed, int skipped,
                                         int kept, int entries)
        {
            string got = "removed=" + actual.Removed + " skipped=" + actual.Skipped +
                         " kept=" + actual.Kept + " entries=" + actual.Entries;
            string want = "removed=" + removed + " skipped=" + skipped +
                          " kept=" + kept + " entries=" + entries;
            Assert(got == want, "expected [" + want + "] got [" + got + "]");
        }

        private static void MakeFiles(string folder, params string[] names)
        {
            Directory.CreateDirectory(folder);
            foreach (string name in names)
                File.WriteAllText(Path.Combine(folder, name), "x");
        }

        private static string Auto { get { return Path.Combine(_recent, Cleaner.AutoDir); } }
        private static string Custom { get { return Path.Combine(_recent, Cleaner.CustomDir); } }

        private static bool Logged(string needle)
        {
            foreach (string line in _log)
                if (line.Contains(needle)) return true;
            return false;
        }

        private static CleanResult Run(JumpMode mode, bool dryRun)
        {
            return Cleaner.Clean(mode, dryRun, delegate (string line) { _log.Add(line); });
        }

        // -- tests -----------------------------------------------------------

        private static void DryRunDeletesNothing()
        {
            Check("dry run deletes nothing", delegate
            {
                MakeFiles(_recent, "one.lnk", "two.lnk");
                CleanResult result = Run(JumpMode.Skip, true);
                AssertResult(result, 0, 0, 0, 0);
                Assert(Directory.GetFiles(_recent).Length == 2, "files were deleted");
                Assert(Logged("would remove: one.lnk"), "missing preview line");
            });
        }

        private static void RealRunRemovesLooseFiles()
        {
            Check("real run removes loose files", delegate
            {
                MakeFiles(_recent, "one.lnk", "two.lnk", "three.lnk");
                CleanResult result = Run(JumpMode.Skip, false);
                AssertResult(result, 3, 0, 0, 0);
                Assert(Directory.GetFiles(_recent).Length == 0, "files survived");
            });
        }

        private static void SkipModeLeavesJumpListsAlone()
        {
            Check("skip mode leaves jump lists alone", delegate
            {
                MakeFiles(_recent, "one.lnk");
                MakeFiles(Auto, "a.automaticDestinations-ms");
                MakeFiles(Custom, "c.customDestinations-ms");
                CleanResult result = Run(JumpMode.Skip, false);
                AssertResult(result, 1, 0, 0, 0);
                Assert(Directory.GetFiles(Auto).Length == 1, "auto touched");
                Assert(Directory.GetFiles(Custom).Length == 1, "custom touched");
            });
        }

        private static void AllModeClearsJumpListsButKeepsFolders()
        {
            Check("all mode clears jump lists but keeps the folders", delegate
            {
                MakeFiles(_recent, "one.lnk");
                MakeFiles(Auto, "a.automaticDestinations-ms");
                MakeFiles(Custom, "c.customDestinations-ms");
                CleanResult result = Run(JumpMode.All, false);
                AssertResult(result, 3, 0, 0, 0);
                Assert(Directory.Exists(Auto) && Directory.GetFiles(Auto).Length == 0,
                       "auto folder wrong");
                Assert(Directory.Exists(Custom) && Directory.GetFiles(Custom).Length == 0,
                       "custom folder wrong");
            });
        }

        private static void DesktopIniIsNeverDeleted()
        {
            Check("desktop.ini is never deleted", delegate
            {
                MakeFiles(_recent, "one.lnk", "desktop.ini");
                CleanResult result = Run(JumpMode.Skip, false);
                AssertResult(result, 1, 0, 0, 0);
                Assert(File.Exists(Path.Combine(_recent, "desktop.ini")), "desktop.ini deleted");
                Assert(!Logged("desktop.ini"), "desktop.ini appeared in the log");
            });
        }

        private static void FolderWithOnlyDesktopIniReadsAsEmpty()
        {
            Check("folder with only desktop.ini reads as empty", delegate
            {
                MakeFiles(_recent, "desktop.ini");
                CleanResult result = Run(JumpMode.Skip, false);
                AssertResult(result, 0, 0, 0, 0);
                Assert(Logged("Already empty"), "not reported empty");
            });
        }

        private static void SubdirectoriesAreNeverDeleted()
        {
            Check("subdirectories are never deleted", delegate
            {
                Directory.CreateDirectory(Path.Combine(_recent, "SomeFolder"));
                MakeFiles(_recent, "one.lnk");
                Run(JumpMode.Skip, false);
                Assert(Directory.Exists(Path.Combine(_recent, "SomeFolder")),
                       "subdirectory deleted");
            });
        }

        private static void MissingFoldersHandledGracefully()
        {
            Check("missing folders handled gracefully", delegate
            {
                MakeFiles(_recent, "one.lnk");
                CleanResult result = Run(JumpMode.KeepPinned, false);
                Assert(result.Removed == 1, "loose file not removed");
                int notFound = 0;
                foreach (string line in _log)
                    if (line.Contains("Skipping (not found)")) notFound++;
                Assert(notFound == 2, "expected 2 not-found lines, got " + notFound);
            });
        }

        private static void EmptyFolderReported()
        {
            Check("empty folder reported", delegate
            {
                CleanResult result = Run(JumpMode.Skip, false);
                AssertResult(result, 0, 0, 0, 0);
                Assert(Logged("Already empty"), "not reported empty");
            });
        }

        private static void KeepPinnedLeavesCustomDestinationsAlone()
        {
            Check("keep pinned leaves CustomDestinations alone", delegate
            {
                MakeFiles(Custom, "c.customDestinations-ms");
                CleanResult result = Run(JumpMode.KeepPinned, false);
                Assert(result.Removed == 0 && result.Kept == 1, "custom file was touched");
                Assert(File.Exists(Path.Combine(Custom, "c.customDestinations-ms")),
                       "custom file deleted");
                Assert(Logged("pins can't be verified here"), "missing explanation");
            });
        }

        private static void KeepPinnedDeletesPinFreeJumpLists()
        {
            Check("keep pinned deletes a jump list with no entries", delegate
            {
                // An empty compound file has no entries, so nothing is pinned.
                MakeFiles(Auto, "empty.automaticDestinations-ms");
                WriteEmptyCompoundFile(Path.Combine(Auto, "empty.automaticDestinations-ms"));
                CleanResult result = Run(JumpMode.KeepPinned, false);
                Assert(result.Removed == 1,
                       "pin-free jump list survived (removed=" + result.Removed + ")");
            });
        }

        private static void UnreadableJumpListIsKept()
        {
            Check("unreadable jump list is kept", delegate
            {
                // Not a compound file at all: we can't read its pins, so keep it.
                MakeFiles(Auto, "junk.automaticDestinations-ms");
                CleanResult result = Run(JumpMode.KeepPinned, false);
                Assert(result.Removed == 0 && result.Kept == 1, "unreadable file was deleted");
                Assert(Logged("kept (unreadable, not risking pins)"), "missing explanation");
            });
        }

        private static void ShortFinalSectorIsParsed()
        {
            Check("jump list ending mid-sector still parses", delegate
            {
                Directory.CreateDirectory(Auto);
                string file = Path.Combine(Auto, "cut.automaticDestinations-ms");

                WriteJumpList(file, 2, true);
                int cut = JumpList.PinnedEntryCount(file);
                Assert(cut == 2, "pins miscounted in a file that ends mid-sector: " + cut);

                WriteJumpList(file, 2, false);   // the same list, padded out
                int padded = JumpList.PinnedEntryCount(file);
                Assert(padded == 2, "pins miscounted in a padded file: " + padded);
            });
        }

        private static void ShortFinalSectorDoesNotAbortTheRun()
        {
            Check("jump list ending mid-sector is cleaned, not fatal", delegate
            {
                MakeFiles(_recent, "a.lnk");
                Directory.CreateDirectory(Auto);
                WriteJumpList(Path.Combine(Auto, "cut.automaticDestinations-ms"), 0, true);
                AssertResult(Run(JumpMode.KeepPinned, false), 2, 0, 0, 0);
            });
        }

        private static void ChainPastEndOfFileIsKept()
        {
            Check("jump list whose chain leaves the file is kept", delegate
            {
                Directory.CreateDirectory(Auto);
                string file = Path.Combine(Auto, "broken.automaticDestinations-ms");
                WriteJumpList(file, 0, true);

                // Point the DestList's third link at a sector that isn't there.
                byte[] data = File.ReadAllBytes(file);
                Array.Copy(BitConverter.GetBytes((uint)999), 0, data, 512 + 4 * 4, 4);
                File.WriteAllBytes(file, data);

                Assert(JumpList.PinnedEntryCount(file) == -1,
                       "a chain running off the end must read as unreadable");
                AssertResult(Run(JumpMode.KeepPinned, false), 0, 0, 1, 0);
                Assert(Logged("kept (unreadable, not risking pins)"), "missing explanation");
            });
        }

        private static void EmptyDestListCountsAsPinFree()
        {
            Check("empty DestList stream counts as pin free", delegate
            {
                Directory.CreateDirectory(Auto);
                string file = Path.Combine(Auto, "cleared.automaticDestinations-ms");
                WriteJumpList(file, 0, true);

                // Windows keeps the stream but zeroes its length once an app's
                // list is cleared: size 0 in the DestList directory entry.
                byte[] data = File.ReadAllBytes(file);
                Array.Copy(BitConverter.GetBytes((ulong)0), 0, data, 1024 + DirEntry + 0x78, 8);
                File.WriteAllBytes(file, data);

                Assert(JumpList.PinnedEntryCount(file) == 0, "an empty DestList read as pinned");
                AssertResult(Run(JumpMode.KeepPinned, false), 1, 0, 0, 0);
            });
        }

        private static void UnknownAppKeepsWholeFile()
        {
            Check("unknown app keeps the whole file", delegate
            {
                Assert(JumpList.AppIdFor("deadbeef.automaticDestinations-ms") == null,
                       "unknown app was given an AppID");
                Assert(JumpList.AppIdFor(JumpList.ExplorerJumpList) == JumpList.ExplorerAppId,
                       "Explorer not recognised");
                Assert(JumpList.AppIdFor(JumpList.ExplorerJumpList.ToUpperInvariant())
                       == JumpList.ExplorerAppId, "recognition is case sensitive");
            });
        }

        private static void NormalizeFoldsCaseAndSeparators()
        {
            Check("normalize folds case and separators", delegate
            {
                Assert(JumpList.Normalize(@"C:\Users\Me\") == JumpList.Normalize("c:/users/me"),
                       "paths did not fold together");
            });
        }

        private static void DestListWalkerParsesSyntheticEntries()
        {
            Check("DestList walker parses entries (v4/v3/v1)", delegate
            {
                foreach (uint version in new uint[] { 4, 3, 1 })
                {
                    byte[] data = MakeDestList(new[] { -1, 0, -1 },
                                               new[] { "recent one", "pinned", @"D:\ünïcode" },
                                               version);
                    List<DestEntry> entries = JumpList.Walk(data, version, 3);
                    Assert(entries != null, "v" + version + ": walk returned null");
                    Assert(entries.Count == 3, "v" + version + ": wrong entry count");
                    Assert(entries[0].PinStatus == -1 && entries[1].PinStatus == 0,
                           "v" + version + ": pin statuses wrong");
                    Assert(entries[0].Name == "recent one", "v" + version + ": name 0 wrong");
                    Assert(entries[2].Name == @"D:\ünïcode",
                           "v" + version + ": unicode name mangled");
                }
            });
        }

        private static void DestListWalkerRejectsTrailingGarbage()
        {
            Check("DestList walker rejects malformed streams", delegate
            {
                byte[] good = MakeDestList(new[] { -1, 0 }, new[] { "a", "b" }, 4);
                Assert(JumpList.Walk(good, 4, 2) != null, "valid stream rejected");

                var padded = new byte[good.Length + 9];
                Array.Copy(good, padded, good.Length);
                Assert(JumpList.Walk(padded, 4, 2) == null, "trailing garbage accepted");

                var truncated = new byte[60];
                Array.Copy(good, truncated, 60);
                Assert(JumpList.Walk(truncated, 4, 2) == null, "truncated stream accepted");

                // A count larger than the data must not read past the end.
                Assert(JumpList.Walk(good, 4, 99) == null, "over-long count accepted");
            });
        }

        // -- fixtures --------------------------------------------------------

        private static byte[] MakeDestList(int[] pins, string[] names, uint version)
        {
            int pinned = 0;
            foreach (int pin in pins) if (pin >= 0) pinned++;

            var output = new MemoryStream();
            output.Write(BitConverter.GetBytes(version), 0, 4);
            output.Write(BitConverter.GetBytes((uint)pins.Length), 0, 4);
            output.Write(BitConverter.GetBytes((uint)pinned), 0, 4);
            output.Write(new byte[20], 0, 20);

            int nameLenOffset = version >= 3 ? 0x80 : 0x70;
            int trailer = version >= 4 ? 4 : 0;
            for (int i = 0; i < pins.Length; i++)
            {
                var entry = new byte[nameLenOffset + 2];
                Array.Copy(BitConverter.GetBytes(pins[i]), 0, entry, 0x6C, 4);
                Array.Copy(BitConverter.GetBytes((ushort)names[i].Length), 0, entry,
                           nameLenOffset, 2);
                output.Write(entry, 0, entry.Length);
                byte[] encoded = Encoding.Unicode.GetBytes(names[i]);
                output.Write(encoded, 0, encoded.Length);
                if (trailer > 0) output.Write(new byte[trailer], 0, trailer);
            }
            return output.ToArray();
        }

        /// <summary>
        /// A compound file shaped like a real jump list: 512-byte sectors and a
        /// DestList too big for the mini stream, so it lives in the FAT chain.
        /// With <paramref name="truncate"/> the file stops at the end of the
        /// stream's real bytes, the way Windows writes them, leaving its last
        /// sector short; otherwise it is padded out to a whole sector.
        /// </summary>
        private static void WriteJumpList(string path, int pinnedCount, bool truncate)
        {
            const int sectorSize = 512;
            const int entryCount = 30;   // enough bytes to miss the mini-stream cutoff
            const int fatSector = 0, dirSector = 1, firstStreamSector = 2;

            var pins = new int[entryCount];
            var names = new string[entryCount];
            for (int i = 0; i < entryCount; i++)
            {
                pins[i] = i < pinnedCount ? i : -1;
                names[i] = @"C:\entry" + i;
            }
            byte[] stream = MakeDestList(pins, names, 4);
            Assert(stream.Length >= 4096, "fixture must be too big for the mini stream");

            int streamSectors = (stream.Length + sectorSize - 1) / sectorSize;
            int lastSector = firstStreamSector + streamSectors - 1;
            var data = new byte[(lastSector + 2) * sectorSize];   // header, then the sectors

            byte[] signature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
            Array.Copy(signature, data, signature.Length);
            Array.Copy(BitConverter.GetBytes((ushort)9), 0, data, 0x1E, 2);   // 512-byte sectors
            Array.Copy(BitConverter.GetBytes((ushort)6), 0, data, 0x20, 2);   // 64-byte mini
            Array.Copy(BitConverter.GetBytes((uint)1), 0, data, 0x2C, 4);     // 1 FAT sector
            Array.Copy(BitConverter.GetBytes((uint)dirSector), 0, data, 0x30, 4);
            Array.Copy(BitConverter.GetBytes((uint)4096), 0, data, 0x38, 4);  // mini cutoff
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFE), 0, data, 0x3C, 4);  // no mini FAT
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFE), 0, data, 0x44, 4);  // no DIFAT
            Array.Copy(BitConverter.GetBytes((uint)fatSector), 0, data, 0x4C, 4);

            int fat = (fatSector + 1) * sectorSize;
            for (int i = 0; i < sectorSize / 4; i++)
                Array.Copy(BitConverter.GetBytes(0xFFFFFFFF), 0, data, fat + i * 4, 4);
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFD), 0, data, fat, 4);       // FATSECT
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFE), 0, data, fat + 4, 4);   // dir: end
            for (int s = firstStreamSector; s < lastSector; s++)
                Array.Copy(BitConverter.GetBytes((uint)(s + 1)), 0, data, fat + s * 4, 4);
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFE), 0, data, fat + lastSector * 4, 4);

            int dir = (dirSector + 1) * sectorSize;
            WriteDirEntry(data, dir, "Root Entry", 5, 0xFFFFFFFE, 0);
            WriteDirEntry(data, dir + DirEntry, "DestList", 2, firstStreamSector,
                          (ulong)stream.Length);

            int at = (firstStreamSector + 1) * sectorSize;
            Array.Copy(stream, 0, data, at, stream.Length);

            if (truncate)
            {
                var cut = new byte[at + stream.Length];
                Array.Copy(data, cut, cut.Length);
                data = cut;
            }
            File.WriteAllBytes(path, data);
        }

        private const int DirEntry = 128;

        private static void WriteDirEntry(byte[] data, int at, string name, byte type,
                                          uint start, ulong size)
        {
            byte[] encoded = Encoding.Unicode.GetBytes(name);
            Array.Copy(encoded, 0, data, at, encoded.Length);
            Array.Copy(BitConverter.GetBytes((ushort)(encoded.Length + 2)), 0, data, at + 0x40, 2);
            data[at + 0x42] = type;
            Array.Copy(BitConverter.GetBytes(start), 0, data, at + 0x74, 4);
            Array.Copy(BitConverter.GetBytes(size), 0, data, at + 0x78, 8);
        }

        /// <summary>A valid but completely empty compound file.</summary>
        private static void WriteEmptyCompoundFile(string path)
        {
            var data = new byte[512 * 4];
            byte[] signature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
            Array.Copy(signature, data, signature.Length);
            Array.Copy(BitConverter.GetBytes((ushort)9), 0, data, 0x1E, 2);   // 512-byte sectors
            Array.Copy(BitConverter.GetBytes((ushort)6), 0, data, 0x20, 2);   // 64-byte mini
            Array.Copy(BitConverter.GetBytes((uint)1), 0, data, 0x2C, 4);     // 1 FAT sector
            Array.Copy(BitConverter.GetBytes((uint)1), 0, data, 0x30, 4);     // dir at sector 1
            Array.Copy(BitConverter.GetBytes((uint)4096), 0, data, 0x38, 4);  // mini cutoff
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFE), 0, data, 0x3C, 4);  // no mini FAT
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFE), 0, data, 0x44, 4);  // no DIFAT
            Array.Copy(BitConverter.GetBytes((uint)0), 0, data, 0x4C, 4);     // FAT at sector 0

            // FAT sector (file sector 0, at offset 512): mark sectors 0 and 1.
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFD), 0, data, 512, 4);      // FATSECT
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFE), 0, data, 512 + 4, 4);  // dir: end
            for (int i = 2; i < 128; i++)
                Array.Copy(BitConverter.GetBytes(0xFFFFFFFF), 0, data, 512 + i * 4, 4);

            // Directory sector (file sector 1, at offset 1024): just a root entry.
            int dir = 1024;
            byte[] rootName = Encoding.Unicode.GetBytes("Root Entry");
            Array.Copy(rootName, 0, data, dir, rootName.Length);
            Array.Copy(BitConverter.GetBytes((ushort)(rootName.Length + 2)), 0, data,
                       dir + 0x40, 2);
            data[dir + 0x42] = 5;   // root storage
            Array.Copy(BitConverter.GetBytes(0xFFFFFFFE), 0, data, dir + 0x74, 4);
            Array.Copy(BitConverter.GetBytes((ulong)0), 0, data, dir + 0x78, 8);

            File.WriteAllBytes(path, data);
        }
    }
}
