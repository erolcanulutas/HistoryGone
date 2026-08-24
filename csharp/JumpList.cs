using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace HistoryGone
{
    /// <summary>How a jump list's DestList stream read went.</summary>
    internal enum DestStatus
    {
        Ok,          // parsed
        Empty,       // a jump list with no entries at all - nothing pinned to protect
        Unreadable   // locked, or a shape we don't parse - must assume it holds pins
    }

    internal struct DestEntry
    {
        public int PinStatus;   // -1 = not pinned, >= 0 = index in the pinned list
        public string Name;
    }

    /// <summary>
    /// Jump-list reading and, more importantly, jump-list editing.
    ///
    /// Pinned items and recent items share one *.automaticDestinations-ms file,
    /// so deleting the file throws away both. Windows exposes the right tool:
    /// IApplicationDocumentLists enumerates an app's destinations and
    /// IApplicationDestinations.RemoveDestination drops them one at a time,
    /// leaving Explorer to rewrite the file with the pins intact.
    ///
    /// The enumeration includes pinned destinations, so callers must pass the
    /// pinned paths in to be excluded.
    /// </summary>
    internal static class JumpList
    {
        /// <summary>The AppUserModelID owning Quick Access, and the file it hashes to.</summary>
        public const string ExplorerAppId = "Microsoft.Windows.Explorer";
        public const string ExplorerJumpList = "f01b4d95cf55d32a.automaticDestinations-ms";

        private const int HeaderLength = 32;
        private const int OffsetPinStatus = 0x6C;
        private const int OffsetNameLenV1 = 0x70;
        private const int OffsetNameLenV3 = 0x80;
        private const string KnownFolderPrefix = "knownfolder:";

        private const uint SigdnFileSysPath = 0x80058000;

        // -- DestList parsing ------------------------------------------------

        public static DestStatus ReadEntries(string path, out List<DestEntry> entries,
                                             out int headerPinned)
        {
            entries = null;
            headerPinned = 0;

            try
            {
                using (CompoundFile file = CompoundFile.TryOpen(path))
                {
                    if (file == null) return DestStatus.Unreadable;
                    if (!file.HasStream("DestList"))
                    {
                        // A compound file with no streams whatsoever holds no
                        // entries, so there is nothing pinned in it.
                        return file.EntryCount == 0 ? DestStatus.Empty : DestStatus.Unreadable;
                    }

                    byte[] data = file.ReadStream("DestList");
                    if (data == null) return DestStatus.Unreadable;

                    // Windows leaves the DestList stream in place but empty once
                    // an app's jump list is cleared. No bytes means no entries,
                    // so there is nothing pinned to protect.
                    if (data.Length == 0) return DestStatus.Empty;
                    if (data.Length < HeaderLength) return DestStatus.Unreadable;

                    uint version = BitConverter.ToUInt32(data, 0);
                    uint count = BitConverter.ToUInt32(data, 4);
                    headerPinned = (int)BitConverter.ToUInt32(data, 8);

                    entries = Walk(data, version, count);
                    return entries == null ? DestStatus.Unreadable : DestStatus.Ok;
                }
            }
            catch (Exception)
            {
                // A container we can't walk is one file to leave alone, not a
                // reason to abandon the run: the caller keeps it for its pins.
                entries = null;
                headerPinned = 0;
                return DestStatus.Unreadable;
            }
        }

        /// <summary>Walks the entries. Returns null if the layout doesn't fit exactly.</summary>
        internal static List<DestEntry> Walk(byte[] data, uint version, uint count)
        {
            int nameLenOffset = version >= 3 ? OffsetNameLenV3 : OffsetNameLenV1;
            int trailer = version >= 4 ? 4 : 0;

            var result = new List<DestEntry>();
            int offset = HeaderLength;
            for (uint i = 0; i < count; i++)
            {
                if (offset + nameLenOffset + 2 > data.Length) return null;
                int pin = BitConverter.ToInt32(data, offset + OffsetPinStatus);
                int chars = BitConverter.ToUInt16(data, offset + nameLenOffset);
                int start = offset + nameLenOffset + 2;
                int end = start + chars * 2;
                if (end > data.Length) return null;

                var entry = new DestEntry();
                entry.PinStatus = pin;
                entry.Name = System.Text.Encoding.Unicode.GetString(data, start, chars * 2);
                result.Add(entry);

                offset = end + trailer;
            }
            return offset == data.Length ? result : null;
        }

        /// <summary>
        /// Pinned entries in a jump list: >= 0 is the count, -1 means "can't tell,
        /// so assume it has some".
        /// </summary>
        public static int PinnedEntryCount(string path)
        {
            List<DestEntry> entries;
            int headerPinned;
            DestStatus status = ReadEntries(path, out entries, out headerPinned);
            if (status == DestStatus.Empty) return 0;
            if (status != DestStatus.Ok) return -1;

            int walked = 0;
            foreach (DestEntry entry in entries)
                if (entry.PinStatus >= 0) walked++;

            // Fail safe toward "this file has pins" if the two disagree.
            return Math.Max(walked, headerPinned);
        }

        /// <summary>Normalized paths of a jump list's pinned entries.</summary>
        public static HashSet<string> PinnedPaths(string path)
        {
            var paths = new HashSet<string>();
            List<DestEntry> entries;
            int headerPinned;
            if (ReadEntries(path, out entries, out headerPinned) != DestStatus.Ok)
                return paths;

            foreach (DestEntry entry in entries)
            {
                if (entry.PinStatus < 0) continue;
                string name = entry.Name;
                if (name.StartsWith(KnownFolderPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string resolved = KnownFolderPath(name.Substring(KnownFolderPrefix.Length));
                    if (!string.IsNullOrEmpty(resolved)) name = resolved;
                }
                paths.Add(Normalize(name));
            }
            return paths;
        }

        /// <summary>
        /// Folds a path for comparison. A missed match would delete a pinned
        /// entry, so separators and case are levelled before comparing.
        /// </summary>
        public static string Normalize(string path)
        {
            if (path == null) return string.Empty;
            return path.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        }

        public static string KnownFolderPath(string folderGuid)
        {
            Guid id;
            try
            {
                id = new Guid(folderGuid);
            }
            catch (Exception)
            {
                return null;
            }

            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out buffer) != 0)
                    return null;
                return Marshal.PtrToStringUni(buffer);
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer);
            }
        }

        /// <summary>AppUserModelID for a jump-list file, if we know it.
        ///
        /// The file name is a hash of the AppID and can't be reversed, so this
        /// only works for apps we can name outright. Explorer is the one that
        /// matters: it owns Quick Access.</summary>
        public static string AppIdFor(string jumpListName)
        {
            return string.Equals(jumpListName, ExplorerJumpList,
                                 StringComparison.OrdinalIgnoreCase)
                ? ExplorerAppId : null;
        }

        // -- entry removal ---------------------------------------------------

        /// <summary>
        /// Drops an app's recent/frequent destinations, keeping the pinned ones.
        /// Entries with no readable path are kept. Throws on COM failure.
        /// </summary>
        public static void RemoveUnpinned(string appId, HashSet<string> pinned, bool dryRun,
                                          out List<string> removed, out List<string> kept)
        {
            removed = new List<string>();
            kept = new List<string>();
            var seen = new HashSet<string>();

            object listsObj = Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("86bec222-30f2-47e0-9f25-60d11cd75c28")));
            var lists = (IApplicationDocumentLists)listsObj;
            IApplicationDestinations destinations = null;

            try
            {
                lists.SetAppID(appId);
                if (!dryRun)
                {
                    object destObj = Activator.CreateInstance(
                        Type.GetTypeFromCLSID(new Guid("86c14003-4d6b-4ef3-a7b4-0506663b2e68")));
                    destinations = (IApplicationDestinations)destObj;
                    destinations.SetAppID(appId);
                }

                Guid arrayIid = typeof(IObjectArray).GUID;
                Guid itemIid = typeof(IShellItem).GUID;

                foreach (APPDOCLISTTYPE kind in new[] { APPDOCLISTTYPE.Recent,
                                                        APPDOCLISTTYPE.Frequent })
                {
                    object arrayObj;
                    try
                    {
                        lists.GetList(kind, 0, ref arrayIid, out arrayObj);
                    }
                    catch (COMException)
                    {
                        continue;   // this category simply isn't available
                    }

                    var array = arrayObj as IObjectArray;
                    if (array == null) continue;

                    uint count;
                    array.GetCount(out count);
                    for (uint i = 0; i < count; i++)
                    {
                        object itemObj;
                        try
                        {
                            array.GetAt(i, ref itemIid, out itemObj);
                        }
                        catch (COMException)
                        {
                            continue;
                        }

                        var item = itemObj as IShellItem;
                        if (item == null) continue;

                        string path = DisplayName(item);
                        if (path == null) continue;          // no path: leave it alone
                        string key = Normalize(path);
                        if (!seen.Add(key)) continue;

                        if (pinned.Contains(key))
                        {
                            kept.Add(path);
                        }
                        else if (dryRun)
                        {
                            removed.Add(path);
                        }
                        else
                        {
                            try
                            {
                                destinations.RemoveDestination(item);
                                removed.Add(path);
                            }
                            catch (COMException)
                            {
                                kept.Add(path);
                            }
                        }
                    }
                }
            }
            finally
            {
                if (destinations != null) Marshal.ReleaseComObject(destinations);
                Marshal.ReleaseComObject(lists);
            }
        }

        private static string DisplayName(IShellItem item)
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                item.GetDisplayName(SigdnFileSysPath, out buffer);
                return buffer == IntPtr.Zero ? null : Marshal.PtrToStringUni(buffer);
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer);
            }
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(ref Guid rfid, uint flags,
                                                       IntPtr token, out IntPtr path);
    }

    internal enum APPDOCLISTTYPE { Recent = 0, Frequent = 1 }

    [ComImport, Guid("3c594f9f-9f30-47a1-979a-c9e83d3d0a06"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IApplicationDocumentLists
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void GetList(APPDOCLISTTYPE listType, uint itemsDesired, ref Guid riid,
                     [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("12337d35-94c6-48a0-bce7-6a9c69d4d600"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IApplicationDestinations
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void RemoveDestination([MarshalAs(UnmanagedType.IUnknown)] object item);
        void RemoveAllDestinations();
    }

    [ComImport, Guid("92ca9dcd-5622-4bba-a805-5e9f541bd8c9"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IObjectArray
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid,
                   [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        void BindToHandler(IntPtr bc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint sigdnName, out IntPtr name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }
}
