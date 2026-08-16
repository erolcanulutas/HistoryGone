"""Shell jump-list APIs, reached through raw ctypes vtable calls.

Deleting an ``*.automaticDestinations-ms`` file wipes the user's pinned items
along with their history, because both live in that one file. Windows exposes
the right tool for the job instead: ``IApplicationDocumentLists`` enumerates an
app's jump-list destinations and ``IApplicationDestinations::RemoveDestination``
drops them one at a time, letting Explorer rewrite the file itself.

The enumeration returns pinned destinations too, so callers must pass in the set
of pinned paths (see :func:`cleaner.pinned_paths`) to exclude. Anything whose
path can't be read is left alone rather than guessed at.

No Tkinter import here — this stays headless-testable.
"""

import ctypes
from ctypes import POINTER, byref, c_uint, c_void_p, c_wchar_p, HRESULT

# The AppUserModelID whose jump list holds Quick Access, and the file it hashes
# to. This is the one pin-bearing jump list we can address by name.
EXPLORER_APP_ID = "Microsoft.Windows.Explorer"
EXPLORER_JUMP_LIST = "f01b4d95cf55d32a.automaticDestinations-ms"

_S_OK = 0
_CLSCTX_INPROC_SERVER = 1
_COINIT_APARTMENTTHREADED = 2
_RPC_E_CHANGED_MODE = 0x80010106
_ADLT_RECENT, _ADLT_FREQUENT = 0, 1
_SIGDN_FILESYSPATH = 0x80058000

try:
    _ole32 = ctypes.windll.ole32
    _shell32 = ctypes.windll.shell32
except (AttributeError, OSError):  # not Windows
    _ole32 = _shell32 = None


class _GUID(ctypes.Structure):
    _fields_ = [("Data1", ctypes.c_ulong), ("Data2", ctypes.c_ushort),
                ("Data3", ctypes.c_ushort), ("Data4", ctypes.c_ubyte * 8)]


def _guid(text: str) -> "_GUID":
    g = _GUID()
    if _ole32.CLSIDFromString(text, byref(g)) != _S_OK:
        raise ValueError(text)
    return g


def _interfaces():
    return {
        "doc_lists_clsid": _guid("{86bec222-30f2-47e0-9f25-60d11cd75c28}"),
        "doc_lists_iid": _guid("{3c594f9f-9f30-47a1-979a-c9e83d3d0a06}"),
        "destinations_clsid": _guid("{86c14003-4d6b-4ef3-a7b4-0506663b2e68}"),
        "destinations_iid": _guid("{12337d35-94c6-48a0-bce7-6a9c69d4d600}"),
        "object_array_iid": _guid("{92ca9dcd-5622-4bba-a805-5e9f541bd8c9}"),
        "shell_item_iid": _guid("{43826d1e-e718-42ee-bc55-a1e261c37bfe}"),
    }


def _vcall(ptr, index, restype, argtypes, *args):
    """Call method `index` on a COM object's vtable."""
    vtbl = ctypes.cast(ptr, POINTER(POINTER(c_void_p)))[0]
    proto = ctypes.WINFUNCTYPE(restype, c_void_p, *argtypes)
    return proto(vtbl[index])(ptr, *args)


def _release(ptr):
    if ptr:
        _vcall(ptr, 2, ctypes.c_ulong, [])


def _create(clsid, iid):
    ptr = c_void_p()
    hr = _ole32.CoCreateInstance(byref(clsid), None, _CLSCTX_INPROC_SERVER,
                                 byref(iid), byref(ptr))
    if hr != _S_OK:
        raise OSError(f"CoCreateInstance failed: 0x{hr & 0xFFFFFFFF:08x}")
    return ptr


def _item_path(item):
    """Filesystem path of an IShellItem, or None if it has none."""
    out = c_wchar_p()
    if _vcall(item, 5, HRESULT, [c_uint, POINTER(c_wchar_p)],
              _SIGDN_FILESYSPATH, byref(out)) != _S_OK:
        return None
    value = out.value
    _ole32.CoTaskMemFree(out)
    return value


def known_folder_path(folder_guid: str):
    """Resolve a ``knownfolder:{GUID}`` DestList name to a real path."""
    if _shell32 is None:
        return None
    try:
        g = _guid("{" + folder_guid.strip("{}") + "}")
    except ValueError:
        return None
    out = c_wchar_p()
    if _shell32.SHGetKnownFolderPath(byref(g), 0, None, byref(out)) != _S_OK:
        return None
    value = out.value
    _ole32.CoTaskMemFree(out)
    return value


def normalize(path: str) -> str:
    """Fold a path for comparison. A missed match would delete a pinned entry,
    so separators and case are levelled before comparing."""
    return path.replace("/", "\\").rstrip("\\").casefold()


def available() -> bool:
    return _ole32 is not None


class _Com:
    """CoInitialize/CoUninitialize for the calling thread (the GUI worker)."""

    def __enter__(self):
        hr = _ole32.CoInitializeEx(None, _COINIT_APARTMENTTHREADED)
        # Already initialised in another mode: usable, but not ours to undo.
        self._uninit = (hr & 0xFFFFFFFF) != _RPC_E_CHANGED_MODE
        return self

    def __exit__(self, *exc):
        if self._uninit:
            _ole32.CoUninitialize()
        return False


def remove_unpinned(app_id: str, pinned: set, dry_run: bool):
    """Drop an app's recent/frequent jump-list entries, keeping pinned ones.

    pinned: normalized paths that must survive (see :func:`normalize`).
    Returns (removed_paths, kept_paths). Entries with no readable path are kept.
    """
    if not available():
        return [], []

    removed, kept, seen = [], [], set()
    iid = _interfaces()

    with _Com():
        lists = dest = None
        try:
            lists = _create(iid["doc_lists_clsid"], iid["doc_lists_iid"])
            if _vcall(lists, 3, HRESULT, [c_wchar_p], app_id) != _S_OK:
                return [], []
            if not dry_run:
                dest = _create(iid["destinations_clsid"], iid["destinations_iid"])
                if _vcall(dest, 3, HRESULT, [c_wchar_p], app_id) != _S_OK:
                    return [], []

            for kind in (_ADLT_RECENT, _ADLT_FREQUENT):
                arr = c_void_p()
                if _vcall(lists, 4, HRESULT,
                          [c_uint, c_uint, POINTER(_GUID), POINTER(c_void_p)],
                          kind, 0, byref(iid["object_array_iid"]),
                          byref(arr)) != _S_OK:
                    continue
                try:
                    count = c_uint()
                    _vcall(arr, 3, HRESULT, [POINTER(c_uint)], byref(count))
                    for i in range(count.value):
                        item = c_void_p()
                        if _vcall(arr, 4, HRESULT,
                                  [c_uint, POINTER(_GUID), POINTER(c_void_p)],
                                  i, byref(iid["shell_item_iid"]),
                                  byref(item)) != _S_OK:
                            continue
                        try:
                            path = _item_path(item)
                            if path is None:
                                continue
                            key = normalize(path)
                            if key in seen:
                                continue
                            seen.add(key)
                            if key in pinned:
                                kept.append(path)
                            elif dry_run:
                                removed.append(path)
                            elif _vcall(dest, 4, HRESULT, [c_void_p],
                                        item) == _S_OK:
                                removed.append(path)
                            else:
                                kept.append(path)
                        finally:
                            _release(item)
                finally:
                    _release(arr)
        finally:
            _release(dest)
            _release(lists)

    return removed, kept
