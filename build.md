# HistoryGone — build

The shipped app is C#. `HistoryGone.exe` in the project root is a single,
self-contained, native Windows executable — 210 KB, no installer, no runtime to
unpack, nothing beside it. Copy that one file anywhere (a USB stick, another PC)
and it runs. It writes no settings file, so it leaves nothing behind.

It targets .NET Framework 4.8, which ships with Windows 10 and 11, so no runtime
install is needed on any modern Windows machine.

## Compiling

The compiler ships with Windows — no SDK, no NuGet, no downloads:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /platform:anycpu /optimize+ /win32icon:HistoryGone.ico /resource:HistoryGone.ico,HistoryGone.ico /out:HistoryGone.exe /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll csharp\Program.cs csharp\MainForm.cs csharp\Cleaner.cs csharp\JumpList.cs csharp\CompoundFile.cs csharp\SelfTest.cs csharp\AssemblyInfo.cs
```

Note that `csharp\Tests.cs` is deliberately left out — it has its own `Main`.

- `/target:winexe` → no console window alongside the GUI
- `/win32icon:` → the file's icon in Explorer
- `/resource:` → the same `.ico` again, for the window and taskbar icon. See
  below for why both are needed. Together they are ~370 KB of the 395 KB exe;
  the code is about 25 KB.
- That compiler is C# 5 only, so no string interpolation, no `?.`, no
  expression-bodied members. Keep new code in the same style.

## The icon

`HistoryGone.ico` is checked in, converted from `HistoryGoneLogo.png`. It holds
seven sizes (16/24/32/48/64/128/256): the first six as 32-bit BMP entries, which
every Windows shell understands, and 256×256 as an embedded PNG, which is how
large icons have been packed since Vista. Regenerate it with any PNG → ICO
converter that produces the same spread if the logo ever changes.

One gotcha when checking the result: `System.Drawing.Icon` cannot read
PNG-compressed entries and silently falls back to the next size down, so it will
report 128×128 for a 256 request even on a perfectly good file. Verify the large
size by parsing the `.ico` directory rather than trusting a round-trip through
GDI+.

### Window and taskbar icon

An exe needs the icon in **two** places, and `/win32icon:` only covers one of
them:

- `/win32icon:` sets the *file's* icon — what Explorer draws next to the exe.
- `Form.Icon` sets the *window's* icon — the title bar and the taskbar button.
  Left unset it stays the stock WinForms icon, which is what shipped by mistake
  at first: Explorer showed the right icon while the running app showed coloured
  blocks.

So the `.ico` is embedded a second time as a managed resource
(`/resource:HistoryGone.ico,HistoryGone.ico`) and `MainForm.ApplyOwnIcon` loads
it whole in the constructor. That duplication is deliberate — it costs ~185 KB,
and it is what makes `Form.Icon` a real multi-size icon so Windows can pick 16px
for the title bar and something larger for the taskbar.

A dead end worth recording, in case it looks like an obvious saving: reading the
icon back out of the exe's own win32 resources with `LoadImage` and setting it
with `WM_SETICON` avoids the duplication and *does* make `WM_GETICON` report the
right icon at both sizes — but the taskbar button ignores it and keeps drawing
the stock icon, because it follows `Form.Icon`. Verifying that fix by querying
`WM_GETICON` says it worked; a screenshot says it didn't. Check the screenshot.

Related trap:

- **Don't add a DPI-aware manifest** without doing the layout work to match.
  The form positions every control in absolute pixels and sets no
  `AutoScaleDimensions`, so nothing scales itself. Declaring DPI awareness was
  measured: the window dropped from 1052×978 to 526×511 physical pixels on a
  200 %% display, i.e. half size. Today Windows bitmap-stretches the window
  instead, which keeps it readable at the cost of some softness — the icon is
  upscaled along with everything else. Making it genuinely DPI-aware means
  switching the layout to scale, not just adding the manifest.

## Source layout

| File | What it does |
| --- | --- |
| `csharp\Program.cs` | Entry point; routes `--selftest` to the console check |
| `csharp\MainForm.cs` | WinForms UI, worker thread, log plumbing |
| `csharp\Cleaner.cs` | The cleanup itself — no UI, drivable headless |
| `csharp\JumpList.cs` | DestList parsing, pin detection, shell COM interop |
| `csharp\CompoundFile.cs` | Minimal OLE compound file reader |
| `csharp\SelfTest.cs` | `--selftest`: read-only check against real jump lists |
| `csharp\AssemblyInfo.cs` | Name and version shown in the exe's file properties |
| `csharp\Tests.cs` | Test harness for the destructive logic |

## Tests

Two things to run.

**Unit tests** — build the harness as its own exe and run it:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:exe /main:HistoryGone.Tests /out:RunTests.exe /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll csharp\Cleaner.cs csharp\JumpList.cs csharp\CompoundFile.cs csharp\Tests.cs
RunTests.exe
```

Every test points `%APPDATA%` at a throwaway folder, so the real Recent folder is
never touched. 20 tests covering dry runs, deletion counts, `desktop.ini`
protection, subdirectory safety, the three jump-list modes, pin protection,
containers that end mid-sector or run off the end, and the DestList walker
against synthetic v1/v3/v4 streams plus malformed ones.

**Self-check** — the shipped exe, run read-only against this machine's real
jump lists:

```
HistoryGone.exe --selftest
```

It prints the pinned count per jump list, the resolved pinned paths, and a full
dry run on a worker thread. Deletes nothing. Use it to confirm the compound-file
reader and the COM interop still work after a change.

## Jump lists and pinned items

Pinned items and recent items live inside the *same*
`.automaticDestinations-ms` file, so deleting the file throws away both. Quick
Access pinned folders are all in `f01b4d95cf55d32a.automaticDestinations-ms`.

The default mode ("Clear recent items, keep pinned ones") reads each file's
`DestList` stream and branches on what it finds:

- **No pinned entries** → delete the file outright.
- **Some pinned entries** → don't touch the file. Instead ask Windows to drop
  the unpinned destinations one at a time, via `IApplicationDocumentLists` (to
  enumerate) and `IApplicationDestinations.RemoveDestination` (to remove).
  Explorer rewrites the file itself, so the pins survive intact. This is what
  clears File Explorer's own history without losing Quick Access pins.
- **Unreadable, or an app we can't name** → keep the whole file. Never guess.

The enumeration returns pinned destinations as well, so the pinned paths are
read out of `DestList` first and excluded — `knownfolder:{GUID}` entries are
resolved through `SHGetKnownFolderPath` so they can be matched against what the
shell reports.

`CompoundFile.cs` reads the jump-list container by hand rather than calling
`StgOpenStorage`, because that API demands a sharing mode Explorer won't grant
while it has the file open. The file is small; it's read into memory and walked
there.

One thing the compound-file spec says and Windows doesn't do: **the last sector
of a jump list is usually short.** The file stops where its last stream stops
instead of being padded out to a sector boundary — a 15362-byte `DestList` ends
2 bytes into a 512-byte sector, and so does the file. A reader that insists on
whole sectors throws `sector past end of file` on perfectly good jump lists, so
`SectorSpan` clamps the final sector to what is actually there. Only a sector
that *starts* past the end is treated as corruption.

Whatever it decides, a container it cannot walk is one file to skip — never a
reason to abandon the run. `JumpList.ReadEntries` catches parse failures and
reports `Unreadable`, which keeps the file for its pins.

Two limits worth knowing:

- The jump-list *file name* is a hash of the app's AppUserModelID, and the hash
  can't be reversed. So the per-entry cleanup only runs for apps whose AppID we
  know by name — currently File Explorer, the one that owns Quick Access. Any
  other app that has pinned items keeps its whole file.
- A jump list that Explorer holds open at that moment reads as unreadable and is
  kept. Re-running usually clears it; "Restart Explorer when done" helps.

## Why C#, not Python

This started as a Python/Tkinter app packaged with PyInstaller, and neither
packaging mode worked out:

- `--onefile` failed intermittently at launch with `Failed to load Python DLL
  '...\Temp\_MEI179802\python313.dll'. LoadLibrary: The specified module could
  not be found.` A one-file PyInstaller exe is a self-extracting archive that
  unpacks the interpreter to `%TEMP%` on every launch, and that step is what
  broke. UPX (not installed), low disk space (327 GB free), and stale `_MEI`
  folders were each tested and ruled out; the failure never reproduced on
  demand, which made it impossible to fix with confidence.
- `--onedir` was reliable — no unpack step — but ships a folder of ~950 files
  next to the exe, which isn't portable in any useful sense.

C# sidesteps the whole problem: no interpreter to unpack, so the failure mode
does not exist. It also starts in about a second instead of five or six, and
runs as one process instead of a bootstrap plus a child.

The Python version is gone from the tree, but `CompoundFile.cs` was cross-checked
against it while both existed — the Python implementation used `olefile` to read
the same jump lists, and the two agreed on pinned counts and on every resolved
pinned path. If you need it, it is in the history: `git show 80dcc8d:python-reference/cleaner.py`.
