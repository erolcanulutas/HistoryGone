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

`HistoryGone.ico` is generated from `HistoryGoneLogo.png` by `tools\MakeIcon.cs`.
Rebuild it after changing the logo:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:exe /out:MakeIcon.exe /reference:System.dll /reference:System.Drawing.dll tools\MakeIcon.cs
MakeIcon.exe HistoryGoneLogo.png HistoryGone.ico
```

It writes seven sizes (16/24/32/48/64/128/256). The first six are stored as
32-bit BMP entries, which every Windows shell understands; 256×256 is stored as
an embedded PNG, which is how large icons have been packed since Vista. Note
that `System.Drawing.Icon` cannot read PNG-compressed entries, so verifying the
256 size means parsing the `.ico` directory directly rather than trusting a
round-trip through GDI+.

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
| `tools\MakeIcon.cs` | PNG → ICO converter for the app icon |

## Tests

Two things to run.

**Unit tests** — build the harness as its own exe and run it:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:exe /main:HistoryGone.Tests /out:RunTests.exe /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll csharp\Cleaner.cs csharp\JumpList.cs csharp\CompoundFile.cs csharp\Tests.cs
RunTests.exe
```

Every test points `%APPDATA%` at a throwaway folder, so the real Recent folder is
never touched. 16 tests covering dry runs, deletion counts, `desktop.ini`
protection, subdirectory safety, the three jump-list modes, pin protection, and
the DestList walker against synthetic v1/v3/v4 streams plus malformed ones.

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

Two limits worth knowing:

- The jump-list *file name* is a hash of the app's AppUserModelID, and the hash
  can't be reversed. So the per-entry cleanup only runs for apps whose AppID we
  know by name — currently File Explorer, the one that owns Quick Access. Any
  other app that has pinned items keeps its whole file.
- A jump list that Explorer holds open at that moment reads as unreadable and is
  kept. Re-running usually clears it; "Restart Explorer when done" helps.

## `python-reference\`

The original Python implementation, kept as a reference. Same algorithm, with
41 unit tests:

```
cd python-reference
python -m unittest test_cleaner
```

It needs `olefile` (`pip install olefile`). The C# compound-file reader was
cross-checked against it: both report identical pinned counts and identical
resolved pinned paths for every jump list on this machine.

It is not the shipped app. Packaging it with PyInstaller was abandoned after
repeated launch failures — see below.

## Why not PyInstaller

The Python build was packaged two ways and neither worked out:

- `--onefile` failed intermittently at launch with `Failed to load Python DLL
  '...\Temp\_MEI179802\python313.dll'. LoadLibrary: The specified module could
  not be found.` A one-file PyInstaller exe is a self-extracting archive that
  unpacks the interpreter to `%TEMP%` on every launch, and that step is what
  broke. UPX (not installed), low disk space (327 GB free), and stale `_MEI`
  folders were each tested and ruled out; the failure never reproduced on demand,
  which made it impossible to fix with confidence.
- `--onedir` was reliable — no unpack step — but ships a folder of ~950 files
  next to the exe, which isn't portable in any useful sense.

The C# build sidesteps the whole problem: there is no interpreter to unpack, so
the failure mode does not exist. It also starts in about a second instead of
five or six, and runs as one process instead of a bootstrap plus a child.
Verified with 15 consecutive launches — zero failures, zero `%TEMP%` folders
created.
