"""Unit tests for cleaner.py — run against a temp dir, never the real Recent folder."""

import struct
import tempfile
import unittest
from pathlib import Path

import cleaner
import jumplist
from cleaner import JUMP_ALL, JUMP_KEEP_PINNED, JUMP_SKIP


def make_destlist(entries, version=4):
    """Build a synthetic DestList stream. entries: list of (pin_status, name)."""
    n_pinned = sum(1 for pin, _ in entries if pin >= 0)
    out = struct.pack("<III", version, len(entries), n_pinned) + b"\x00" * 20
    name_len_off = cleaner._OFF_NAME_LEN_V3 if version >= 3 else cleaner._OFF_NAME_LEN_V1
    trailer = 4 if version >= 4 else 0
    for pin, name in entries:
        encoded = name.encode("utf-16-le")
        entry = bytearray(name_len_off + 2)
        struct.pack_into("<i", entry, cleaner._OFF_PIN_STATUS, pin)
        struct.pack_into("<H", entry, name_len_off, len(name))
        out += bytes(entry) + encoded + b"\x00" * trailer
    return out


class WalkPinnedTest(unittest.TestCase):
    """The DestList parser, exercised without needing a real compound file."""

    def test_counts_pinned_entries_v4(self):
        data = make_destlist([(-1, "recent one"), (0, "pinned"), (-1, "recent two")])
        self.assertEqual(cleaner._walk_pinned(data, 4, 3), 1)

    def test_counts_pinned_entries_v3(self):
        data = make_destlist([(0, "a"), (1, "b")], version=3)
        self.assertEqual(cleaner._walk_pinned(data, 3, 2), 2)

    def test_counts_pinned_entries_v1(self):
        data = make_destlist([(-1, "a"), (2, "b")], version=1)
        self.assertEqual(cleaner._walk_pinned(data, 1, 2), 1)

    def test_all_unpinned(self):
        data = make_destlist([(-1, "a"), (-1, "b")])
        self.assertEqual(cleaner._walk_pinned(data, 4, 2), 0)

    def test_truncated_stream_returns_none(self):
        data = make_destlist([(-1, "a"), (0, "b")])[:60]
        self.assertIsNone(cleaner._walk_pinned(data, 4, 2))

    def test_trailing_garbage_returns_none(self):
        data = make_destlist([(-1, "a")]) + b"\xff" * 9
        self.assertIsNone(cleaner._walk_pinned(data, 4, 1))

    def test_entry_names_round_trip(self):
        data = make_destlist([(-1, r"D:\Films\ünïcode"), (0, r"C:\Pinned")])
        got = list(cleaner._entries(data, 4, 2))
        self.assertEqual(got, [(-1, r"D:\Films\ünïcode"), (0, r"C:\Pinned")])


class PinnedPathsTest(unittest.TestCase):
    """pinned_paths() turns DestList rows into paths the shell can be matched on."""

    def setUp(self):
        self.real_read = cleaner._read_destlist
        self.real_known = jumplist.known_folder_path
        jumplist.known_folder_path = lambda g: {
            "{754AC886-DF64-4CBA-86B5-F7FBF4FBCEF5}": r"C:\Users\me\Desktop",
        }.get(g.upper())

    def tearDown(self):
        cleaner._read_destlist = self.real_read
        jumplist.known_folder_path = self.real_known

    def use(self, entries, version=4):
        data = make_destlist(entries, version)
        cleaner._read_destlist = lambda p: (
            cleaner.DEST_OK, (data, version, len(entries), 0))

    def test_only_pinned_rows_are_returned(self):
        self.use([(-1, r"D:\recent"), (0, r"D:\pinned")])
        self.assertEqual(cleaner.pinned_paths(Path("x")), {r"d:\pinned"})

    def test_known_folder_is_resolved(self):
        self.use([(1, "knownfolder:{754AC886-DF64-4CBA-86B5-F7FBF4FBCEF5}")])
        self.assertEqual(cleaner.pinned_paths(Path("x")), {r"c:\users\me\desktop"})

    def test_unresolvable_known_folder_falls_back_to_raw_name(self):
        self.use([(1, "knownfolder:{00000000-0000-0000-0000-000000000000}")])
        self.assertEqual(cleaner.pinned_paths(Path("x")),
                         {"knownfolder:{00000000-0000-0000-0000-000000000000}"})

    def test_trailing_separator_is_normalized_away(self):
        self.use([(0, "D:\\pinned\\")])
        self.assertEqual(cleaner.pinned_paths(Path("x")), {r"d:\pinned"})

    def test_unreadable_file_yields_empty_set(self):
        cleaner._read_destlist = lambda p: (cleaner.DEST_UNREADABLE, None)
        self.assertEqual(cleaner.pinned_paths(Path("x")), set())

    def test_empty_jump_list_yields_empty_set(self):
        cleaner._read_destlist = lambda p: (cleaner.DEST_EMPTY, None)
        self.assertEqual(cleaner.pinned_paths(Path("x")), set())


class PinnedCountStatusTest(unittest.TestCase):
    """An empty jump list has no pins to protect; an unreadable one might."""

    def setUp(self):
        self.real_read = cleaner._read_destlist

    def tearDown(self):
        cleaner._read_destlist = self.real_read

    def test_empty_counts_as_zero_pins(self):
        cleaner._read_destlist = lambda p: (cleaner.DEST_EMPTY, None)
        self.assertEqual(cleaner.pinned_entry_count(Path("x")), 0)

    def test_unreadable_counts_as_unknown(self):
        cleaner._read_destlist = lambda p: (cleaner.DEST_UNREADABLE, None)
        self.assertIsNone(cleaner.pinned_entry_count(Path("x")))


class CleanerTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.base = Path(self.tmp.name) / "Recent"
        self.base.mkdir()
        self.lines: list[str] = []

        # Point the module at the temp dir instead of %APPDATA%.
        self.real_recent_dir = cleaner.recent_dir
        cleaner.recent_dir = lambda: self.base

        self.real_pinned_count = cleaner.pinned_entry_count
        self.pin_counts: dict[str, object] = {}
        cleaner.pinned_entry_count = lambda p: self.pin_counts.get(p.name, 0)

        # No shell calls by default: every pin-bearing file is an unknown app.
        self.real_app_id = cleaner._app_id_for
        cleaner._app_id_for = lambda name: None

        self.real_remove = jumplist.remove_unpinned
        self.real_paths = cleaner.pinned_paths

    def tearDown(self):
        cleaner.recent_dir = self.real_recent_dir
        cleaner.pinned_entry_count = self.real_pinned_count
        cleaner._app_id_for = self.real_app_id
        cleaner.pinned_paths = self.real_paths
        jumplist.remove_unpinned = self.real_remove
        self.tmp.cleanup()

    def log(self, line: str):
        self.lines.append(line)

    def make_files(self, folder: Path, names):
        folder.mkdir(parents=True, exist_ok=True)
        for name in names:
            (folder / name).write_text("x")

    def make_jump_lists(self, auto=("a.automaticDestinations-ms",),
                        custom=("c.customDestinations-ms",)):
        self.make_files(self.base / cleaner.AUTO_DIR, auto)
        self.make_files(self.base / cleaner.CUSTOM_DIR, custom)

    def logged(self, needle):
        return any(needle in line for line in self.lines)

    def stub_shell(self, removed, kept):
        """Make the pin-bearing file look like a known app with a working API."""
        cleaner._app_id_for = lambda name: "Some.App"
        cleaner.pinned_paths = lambda p: {"c:\\pinned"}
        calls = []

        def fake_remove(app_id, pinned, dry_run):
            calls.append((app_id, pinned, dry_run))
            return (list(removed), list(kept))

        jumplist.remove_unpinned = fake_remove
        return calls

    # -- basic behaviour -------------------------------------------------

    def test_dry_run_deletes_nothing(self):
        self.make_files(self.base, ["one.lnk", "two.lnk"])
        result = cleaner.clean(JUMP_SKIP, dry_run=True, log=self.log)

        self.assertEqual(result, (0, 0, 0, 0))
        self.assertEqual(len(list(self.base.glob("*.lnk"))), 2)
        self.assertTrue(self.logged("would remove: one.lnk"))

    def test_real_run_removes_loose_files(self):
        self.make_files(self.base, ["one.lnk", "two.lnk", "three.lnk"])
        result = cleaner.clean(JUMP_SKIP, dry_run=False, log=self.log)

        self.assertEqual(result, (3, 0, 0, 0))
        self.assertEqual(list(self.base.glob("*.lnk")), [])

    def test_skip_mode_leaves_destination_folders_untouched(self):
        self.make_files(self.base, ["one.lnk"])
        self.make_jump_lists()
        result = cleaner.clean(JUMP_SKIP, dry_run=False, log=self.log)

        self.assertEqual(result, (1, 0, 0, 0))
        self.assertEqual(len(list((self.base / cleaner.AUTO_DIR).iterdir())), 1)
        self.assertEqual(len(list((self.base / cleaner.CUSTOM_DIR).iterdir())), 1)

    def test_all_mode_clears_jump_lists_but_keeps_the_folders(self):
        self.make_files(self.base, ["one.lnk"])
        self.make_jump_lists()
        result = cleaner.clean(JUMP_ALL, dry_run=False, log=self.log)

        self.assertEqual(result, (3, 0, 0, 0))
        for name in (cleaner.AUTO_DIR, cleaner.CUSTOM_DIR):
            folder = self.base / name
            self.assertTrue(folder.is_dir())
            self.assertEqual(list(folder.iterdir()), [])

    def test_all_mode_deletes_pinned_files_too(self):
        self.make_jump_lists(auto=("pinned.automaticDestinations-ms",))
        self.pin_counts["pinned.automaticDestinations-ms"] = 5
        result = cleaner.clean(JUMP_ALL, dry_run=False, log=self.log)

        self.assertEqual(result.removed, 2)
        self.assertEqual(result.kept, 0)

    # -- pin protection at file level ------------------------------------

    def test_keep_pinned_protects_files_holding_pins(self):
        self.make_files(self.base, ["one.lnk"])
        self.make_jump_lists(
            auto=("pinned.automaticDestinations-ms", "plain.automaticDestinations-ms"),
            custom=(),
        )
        self.pin_counts["pinned.automaticDestinations-ms"] = 5

        result = cleaner.clean(JUMP_KEEP_PINNED, dry_run=False, log=self.log)

        auto = self.base / cleaner.AUTO_DIR
        self.assertTrue((auto / "pinned.automaticDestinations-ms").exists())
        self.assertFalse((auto / "plain.automaticDestinations-ms").exists())
        self.assertEqual((result.removed, result.kept), (2, 1))
        self.assertTrue(self.logged("kept whole (unknown app"))

    def test_keep_pinned_never_deletes_in_dry_run(self):
        self.make_jump_lists(auto=("pinned.automaticDestinations-ms",), custom=())
        self.pin_counts["pinned.automaticDestinations-ms"] = 3

        result = cleaner.clean(JUMP_KEEP_PINNED, dry_run=True, log=self.log)

        self.assertEqual(result, (0, 0, 1, 0))
        self.assertTrue(
            (self.base / cleaner.AUTO_DIR / "pinned.automaticDestinations-ms").exists())

    def test_unreadable_jump_list_is_kept_not_deleted(self):
        self.make_jump_lists(auto=("broken.automaticDestinations-ms",), custom=())
        self.pin_counts["broken.automaticDestinations-ms"] = None

        result = cleaner.clean(JUMP_KEEP_PINNED, dry_run=False, log=self.log)

        self.assertEqual((result.removed, result.kept), (0, 1))
        self.assertTrue(
            (self.base / cleaner.AUTO_DIR / "broken.automaticDestinations-ms").exists())
        self.assertTrue(self.logged("kept (unreadable, not risking pins)"))

    def test_keep_pinned_leaves_custom_destinations_alone(self):
        self.make_jump_lists(auto=(), custom=("c.customDestinations-ms",))
        result = cleaner.clean(JUMP_KEEP_PINNED, dry_run=False, log=self.log)

        self.assertEqual((result.removed, result.kept), (0, 1))
        self.assertTrue(
            (self.base / cleaner.CUSTOM_DIR / "c.customDestinations-ms").exists())
        self.assertTrue(self.logged("pins can't be verified here"))

    # -- clearing history inside a pin-bearing file ----------------------

    def test_known_app_has_its_history_entries_cleared(self):
        self.make_jump_lists(auto=("explorer.automaticDestinations-ms",), custom=())
        self.pin_counts["explorer.automaticDestinations-ms"] = 5
        calls = self.stub_shell(removed=[r"D:\a", r"D:\b"], kept=[r"C:\pinned"])

        result = cleaner.clean(JUMP_KEEP_PINNED, dry_run=False, log=self.log)

        self.assertEqual(result.entries, 2)
        self.assertEqual(result.kept, 1)     # the file itself is still kept
        self.assertEqual(result.removed, 0)  # and never deleted
        self.assertTrue(
            (self.base / cleaner.AUTO_DIR / "explorer.automaticDestinations-ms").exists())
        self.assertEqual(calls, [("Some.App", {"c:\\pinned"}, False)])
        self.assertTrue(self.logged("cleared 2 history entry(ies), kept 1 pinned"))
        self.assertTrue(self.logged("removed: D:\\a"))
        self.assertTrue(self.logged("pinned, kept: C:\\pinned"))

    def test_dry_run_reports_entries_without_removing_them(self):
        self.make_jump_lists(auto=("explorer.automaticDestinations-ms",), custom=())
        self.pin_counts["explorer.automaticDestinations-ms"] = 5
        calls = self.stub_shell(removed=[r"D:\a"], kept=[])

        result = cleaner.clean(JUMP_KEEP_PINNED, dry_run=True, log=self.log)

        self.assertEqual(result.entries, 1)
        self.assertEqual(calls[0][2], True)  # dry_run threaded through
        self.assertTrue(self.logged("would clear 1 history entry(ies)"))
        self.assertTrue(self.logged("would remove: D:\\a"))

    def test_shell_failure_keeps_the_file_whole(self):
        self.make_jump_lists(auto=("explorer.automaticDestinations-ms",), custom=())
        self.pin_counts["explorer.automaticDestinations-ms"] = 5
        self.stub_shell(removed=[], kept=[])

        def boom(app_id, pinned, dry_run):
            raise OSError("CoCreateInstance failed")

        jumplist.remove_unpinned = boom

        result = cleaner.clean(JUMP_KEEP_PINNED, dry_run=False, log=self.log)

        self.assertEqual((result.entries, result.kept), (0, 1))
        self.assertTrue(self.logged("kept whole (shell API failed"))
        self.assertTrue(
            (self.base / cleaner.AUTO_DIR / "explorer.automaticDestinations-ms").exists())

    def test_unreadable_pins_stop_us_touching_the_shell(self):
        self.make_jump_lists(auto=("explorer.automaticDestinations-ms",), custom=())
        self.pin_counts["explorer.automaticDestinations-ms"] = 5
        self.stub_shell(removed=[r"D:\a"], kept=[])
        cleaner.pinned_paths = lambda p: set()

        result = cleaner.clean(JUMP_KEEP_PINNED, dry_run=False, log=self.log)

        self.assertEqual(result.entries, 0)
        self.assertTrue(self.logged("kept whole (couldn't read its pins)"))

    # -- robustness ------------------------------------------------------

    def test_locked_file_is_skipped_not_fatal(self):
        self.make_files(self.base, ["ok.lnk", "locked.lnk"])
        real_unlink = Path.unlink

        def fake_unlink(self_path, *args, **kwargs):
            if self_path.name == "locked.lnk":
                raise OSError(32, "The process cannot access the file")
            return real_unlink(self_path, *args, **kwargs)

        Path.unlink = fake_unlink
        try:
            result = cleaner.clean(JUMP_SKIP, dry_run=False, log=self.log)
        finally:
            Path.unlink = real_unlink

        self.assertEqual((result.removed, result.skipped), (1, 1))
        self.assertTrue((self.base / "locked.lnk").exists())
        self.assertTrue(self.logged("in use, skipped: locked.lnk"))

    def test_missing_folders_handled_gracefully(self):
        self.make_files(self.base, ["one.lnk"])
        result = cleaner.clean(JUMP_KEEP_PINNED, dry_run=False, log=self.log)

        self.assertEqual(result.removed, 1)
        self.assertEqual(sum("Skipping (not found)" in line for line in self.lines), 2)

    def test_empty_folder_reported(self):
        result = cleaner.clean(JUMP_SKIP, dry_run=False, log=self.log)

        self.assertEqual(result, (0, 0, 0, 0))
        self.assertTrue(self.logged("Already empty"))

    def test_desktop_ini_is_never_deleted(self):
        self.make_files(self.base, ["one.lnk", "desktop.ini"])
        result = cleaner.clean(JUMP_SKIP, dry_run=False, log=self.log)

        # Filtered before the delete loop, so it is neither removed nor skipped.
        self.assertEqual(result, (1, 0, 0, 0))
        self.assertTrue((self.base / "desktop.ini").exists())
        self.assertFalse(any("desktop.ini" in line.lower() for line in self.lines))

    def test_desktop_ini_not_listed_in_preview(self):
        self.make_files(self.base, ["one.lnk", "desktop.ini"])
        cleaner.clean(JUMP_SKIP, dry_run=True, log=self.log)

        self.assertFalse(any("desktop.ini" in line.lower() for line in self.lines))
        self.assertTrue(self.logged("would remove: one.lnk"))

    def test_folder_with_only_desktop_ini_reads_as_empty(self):
        self.make_files(self.base, ["desktop.ini"])
        result = cleaner.clean(JUMP_SKIP, dry_run=False, log=self.log)

        self.assertEqual(result, (0, 0, 0, 0))
        self.assertTrue((self.base / "desktop.ini").exists())
        self.assertTrue(self.logged("Already empty"))

    def test_subdirectories_are_never_deleted(self):
        (self.base / "SomeFolder").mkdir()
        self.make_files(self.base, ["one.lnk"])
        cleaner.clean(JUMP_SKIP, dry_run=False, log=self.log)

        self.assertTrue((self.base / "SomeFolder").is_dir())


class AppIdTest(unittest.TestCase):
    def test_explorer_jump_list_is_recognised(self):
        self.assertEqual(cleaner._app_id_for(jumplist.EXPLORER_JUMP_LIST),
                         jumplist.EXPLORER_APP_ID)

    def test_recognition_is_case_insensitive(self):
        self.assertEqual(cleaner._app_id_for(jumplist.EXPLORER_JUMP_LIST.upper()),
                         jumplist.EXPLORER_APP_ID)

    def test_other_jump_lists_are_unknown(self):
        self.assertIsNone(cleaner._app_id_for("deadbeef.automaticDestinations-ms"))


class NormalizeTest(unittest.TestCase):
    def test_case_and_trailing_separator_are_ignored(self):
        self.assertEqual(jumplist.normalize("C:\\Users\\Me\\"),
                         jumplist.normalize("c:/users/me"))


class RealJumpListTest(unittest.TestCase):
    """Parse this machine's own jump lists, read-only. Skipped if none exist."""

    def setUp(self):
        self.auto = cleaner.recent_dir() / cleaner.AUTO_DIR
        if not self.auto.exists():
            self.skipTest("no AutomaticDestinations folder on this machine")
        self.files = list(self.auto.glob("*.automaticDestinations-ms"))
        if not self.files:
            self.skipTest("no jump-list files to parse")

    def test_every_jump_list_parses_or_reports_unknown(self):
        for f in self.files:
            n = cleaner.pinned_entry_count(f)
            self.assertTrue(n is None or n >= 0, f"{f.name} -> {n!r}")

    def test_explorer_pins_resolve_to_real_directories(self):
        explorer = self.auto / jumplist.EXPLORER_JUMP_LIST
        if not explorer.exists():
            self.skipTest("Explorer jump list not present")
        count = cleaner.pinned_entry_count(explorer)
        paths = cleaner.pinned_paths(explorer)
        self.assertEqual(len(paths), count)
        for p in paths:
            self.assertFalse(p.startswith("knownfolder:"),
                             f"{p} was left unresolved")


if __name__ == "__main__":
    unittest.main()
