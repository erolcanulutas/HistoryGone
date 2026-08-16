"""Core cleanup logic for the Recent Items Cleaner.

Deliberately free of any Tkinter import so it can be unit-tested headless.

Jump-list background
--------------------
An ``*.automaticDestinations-ms`` file is an OLE compound file holding one
shell-link stream per entry plus a ``DestList`` stream that indexes them. Both
the user's *pinned* items and their *recent* items live in that same file, so
deleting the file throws the pinned ones away too. Quick Access pinned folders,
for example, all live in ``f01b4d95cf55d32a.automaticDestinations-ms``.

Each DestList entry carries a pin status: -1 means "not pinned", anything >= 0
is the item's index in the pinned list. Reading that gives us two options in
JUMP_KEEP_PINNED mode:

* No pinned entries anywhere in the file -> just delete it.
* Some pinned entries -> hand the file to :mod:`jumplist`, which asks Windows to
  drop the unpinned destinations individually and leaves the pins in place. If
  that isn't possible (unknown app, API unavailable), keep the whole file.
"""

import os
import struct
import subprocess
import sys
from pathlib import Path
from typing import NamedTuple

import jumplist

try:
    import olefile
except ImportError:  # pin detection unavailable; we fail safe by keeping files
    olefile = None

# Keep spawned helper processes from flashing a console window when the GUI is
# built with PyInstaller's --windowed flag.
_NO_WINDOW = subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0

# Not history — desktop.ini holds the folder's view settings. Compared casefolded.
PROTECTED_NAMES = {"desktop.ini"}

# What to do with the two *Destinations jump-list folders.
JUMP_KEEP_PINNED = "keep_pinned"  # clear recents, never drop a pinned item
JUMP_ALL = "all"                  # clear everything, pinned items included
JUMP_SKIP = "skip"                # don't touch jump lists at all

AUTO_DIR = "AutomaticDestinations"
CUSTOM_DIR = "CustomDestinations"

# DestList offsets shared by every format version seen in the wild.
_HEADER_LEN = 32
_OFF_PIN_STATUS = 0x6C
# Where the UTF-16 name length sits, per DestList version.
_OFF_NAME_LEN_V1 = 0x70
_OFF_NAME_LEN_V3 = 0x80

_KNOWN_FOLDER_PREFIX = "knownfolder:"

# Outcomes of trying to read a jump list's DestList stream.
DEST_OK, DEST_EMPTY, DEST_UNREADABLE = "ok", "empty", "unreadable"


class CleanResult(NamedTuple):
    removed: int = 0   # files deleted
    skipped: int = 0   # tried to delete, file was locked
    kept: int = 0      # files deliberately left alone (hold pinned items)
    entries: int = 0   # individual jump-list entries dropped from kept files


def recent_dir() -> Path:
    return Path(os.environ["APPDATA"]) / "Microsoft" / "Windows" / "Recent"


def target_folders(jump_mode: str) -> list[Path]:
    base = recent_dir()
    folders = [base]
    if jump_mode != JUMP_SKIP:
        folders.append(base / AUTO_DIR)
        folders.append(base / CUSTOM_DIR)
    return folders


# -- DestList parsing ----------------------------------------------------

def _read_destlist(path: Path):
    """Return (status, payload).

    status is DEST_OK with payload (data, version, n_entries, header_pinned),
    DEST_EMPTY for a jump list that holds no entries at all, or DEST_UNREADABLE
    when we can't tell — the file may be locked by Explorer, or in a format we
    don't parse. Callers must treat DEST_UNREADABLE as "might hold pins".
    """
    if olefile is None:
        return DEST_UNREADABLE, None
    try:
        with olefile.OleFileIO(str(path)) as ole:
            if not ole.exists("DestList"):
                # A compound file with no streams whatsoever has no entries,
                # so there is nothing pinned to protect.
                return (DEST_EMPTY, None) if not ole.listdir() else (DEST_UNREADABLE, None)
            data = ole.openstream("DestList").read()
    except Exception:
        return DEST_UNREADABLE, None
    if len(data) < _HEADER_LEN:
        return DEST_UNREADABLE, None
    version, n_entries, header_pinned = struct.unpack_from("<III", data, 0)
    return DEST_OK, (data, version, n_entries, header_pinned)


def _entries(data: bytes, version: int, n_entries: int):
    """Yield (pin_status, name) per DestList entry. Raises ValueError on a
    layout that doesn't fit the stream exactly."""
    if version >= 3:
        name_len_off, trailer = _OFF_NAME_LEN_V3, (4 if version >= 4 else 0)
    else:
        name_len_off, trailer = _OFF_NAME_LEN_V1, 0

    off = _HEADER_LEN
    try:
        for _ in range(n_entries):
            pin_status = struct.unpack_from("<i", data, off + _OFF_PIN_STATUS)[0]
            n_chars = struct.unpack_from("<H", data, off + name_len_off)[0]
            start = off + name_len_off + 2
            end = start + n_chars * 2
            if end > len(data):
                raise ValueError("entry runs past the stream")
            yield pin_status, data[start:end].decode("utf-16-le", "replace")
            off = end + trailer
    except struct.error as exc:
        raise ValueError(str(exc)) from exc
    if off != len(data):
        raise ValueError("entries do not fill the stream")


def _walk_pinned(data: bytes, version: int, n_entries: int):
    """Count pinned entries. None if the layout doesn't fit."""
    try:
        return sum(1 for pin, _ in _entries(data, version, n_entries) if pin >= 0)
    except ValueError:
        return None


def pinned_entry_count(path: Path):
    """Count pinned entries in a jump-list file.

    Returns the number of pinned entries, or ``None`` if the file cannot be
    read or parsed — callers must treat ``None`` as "unknown, so keep it".
    """
    status, payload = _read_destlist(path)
    if status == DEST_EMPTY:
        return 0
    if status != DEST_OK:
        return None
    data, version, n_entries, header_pinned = payload

    walked = _walk_pinned(data, version, n_entries)
    if walked is None:
        # Couldn't walk the entries; fall back to the header's own count.
        return header_pinned
    # Fail safe toward "this file has pins" if the two disagree.
    return max(walked, header_pinned)


def pinned_paths(path: Path) -> set:
    """Normalized paths of the pinned entries in a jump-list file.

    ``knownfolder:{GUID}`` entries are resolved to real paths so they can be
    matched against what the shell reports.
    """
    status, payload = _read_destlist(path)
    if status != DEST_OK:
        return set()
    data, version, n_entries, _ = payload

    paths = set()
    try:
        for pin_status, name in _entries(data, version, n_entries):
            if pin_status < 0:
                continue
            if name.casefold().startswith(_KNOWN_FOLDER_PREFIX):
                resolved = jumplist.known_folder_path(name.split(":", 1)[1])
                name = resolved or name
            paths.add(jumplist.normalize(name))
    except ValueError:
        return set()
    return paths


# -- cleaning ------------------------------------------------------------

def _files_in(folder: Path) -> list[Path]:
    return [f for f in folder.iterdir()
            if f.is_file() and f.name.casefold() not in PROTECTED_NAMES]


def _app_id_for(jump_list_name: str):
    """AppUserModelID for a jump-list file, if we know it.

    The file name is a hash of the AppID, so this only works for the ones we
    can name outright. Explorer is the one that matters: it owns Quick Access.
    """
    if jump_list_name.casefold() == jumplist.EXPLORER_JUMP_LIST.casefold():
        return jumplist.EXPLORER_APP_ID
    return None


def _thin_pinned_file(path: Path, dry_run: bool, log) -> int:
    """Drop the unpinned entries from a pin-bearing jump list. Returns the count."""
    app_id = _app_id_for(path.name)
    if app_id is None or not jumplist.available():
        log(f"  kept whole (unknown app, can't clear its history): {path.name}")
        return 0

    pinned = pinned_paths(path)
    if not pinned:
        log(f"  kept whole (couldn't read its pins): {path.name}")
        return 0

    try:
        removed, kept = jumplist.remove_unpinned(app_id, pinned, dry_run)
    except OSError as exc:
        log(f"  kept whole (shell API failed: {exc}): {path.name}")
        return 0

    verb = "would clear" if dry_run else "cleared"
    log(f"  {path.name}: {verb} {len(removed)} history entry(ies), "
        f"kept {len(kept)} pinned")
    for entry in removed:
        log(f"      {'would remove' if dry_run else 'removed'}: {entry}")
    for entry in kept:
        log(f"      pinned, kept: {entry}")
    return len(removed)


def clean(jump_mode: str, dry_run: bool, log) -> CleanResult:
    """Remove recent-files history.

    jump_mode: one of JUMP_KEEP_PINNED, JUMP_ALL, JUMP_SKIP.
    log: callable(str) -> None  (the GUI passes a function that appends to the log box)
    Returns a CleanResult(removed, skipped, kept, entries).
    """
    removed = skipped = kept = entries = 0

    for folder in target_folders(jump_mode):
        if not folder.exists():
            log(f"Skipping (not found): {folder}")
            continue
        files = _files_in(folder)
        if not files:
            log(f"Already empty: {folder}")
            continue

        is_jump_list = folder.name in (AUTO_DIR, CUSTOM_DIR)
        protect_pins = is_jump_list and jump_mode == JUMP_KEEP_PINNED

        log(f"\n{folder}  ({len(files)} item(s))")

        # CustomDestinations isn't an OLE compound file, so pins can't be read
        # out of it. Keeping pins means leaving the whole folder alone.
        if protect_pins and folder.name == CUSTOM_DIR:
            for f in files:
                log(f"  kept (pins can't be verified here): {f.name}")
                kept += 1
            continue

        for f in files:
            if protect_pins:
                n_pinned = pinned_entry_count(f)
                if n_pinned is None:
                    log(f"  kept (unreadable, not risking pins): {f.name}")
                    kept += 1
                    continue
                if n_pinned > 0:
                    entries += _thin_pinned_file(f, dry_run, log)
                    kept += 1
                    continue
            if dry_run:
                log(f"  would remove: {f.name}")
                continue
            try:
                f.unlink()
                removed += 1
            except OSError:
                # Jump-list files are often locked while Explorer is running.
                log(f"  in use, skipped: {f.name}")
                skipped += 1

    return CleanResult(removed, skipped, kept, entries)


def restart_explorer():
    subprocess.run(["taskkill", "/f", "/im", "explorer.exe"],
                   capture_output=True, creationflags=_NO_WINDOW)
    subprocess.Popen(["explorer.exe"], creationflags=_NO_WINDOW)
