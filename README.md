<p align="center">
  <img src="HistoryGoneLogo.png" alt="HistoryGone" width="160">
</p>

<h1 align="center">HistoryGone</h1>

<p align="center">
  Clears Windows recent-files history — without throwing away your pinned items.
</p>

---

A single 395 KB executable. No installer, no runtime to unpack, nothing beside
it. Copy it to a USB stick and run it anywhere. It writes no settings file, so
it leaves nothing behind.

## Download

Grab `HistoryGone.exe` from the [latest release](../../releases/latest) and run
it. Windows 10 or 11; nothing to install.

Windows SmartScreen may warn about an unrecognised publisher — the binary is
unsigned. Build it yourself from source if you'd rather not take that on trust;
it's a single command, see [Building](#building).

## What it clears

| | |
| --- | --- |
| Recent Items | the loose `.lnk` shortcuts in `%APPDATA%\Microsoft\Windows\Recent` |
| Jump lists | `AutomaticDestinations` — taskbar right-click history and Quick Access |
| Jump lists | `CustomDestinations` — app-defined entries |

`desktop.ini` and any subfolders are never touched.

## The pinned-items problem

Most "clear recent files" scripts delete the whole
`*.automaticDestinations-ms` file. That works, and it also silently wipes your
pinned items — **your pinned Quick Access folders all live inside one of those
files** (`f01b4d95cf55d32a.automaticDestinations-ms`). Pins and history share a
single container.

HistoryGone reads that container before touching it:

- **No pinned entries in the file** → delete the file outright.
- **Some pinned entries** → leave the file alone. Instead ask Windows to drop
  the unpinned destinations individually, through
  `IApplicationDocumentLists` and `IApplicationDestinations::RemoveDestination`.
  Explorer rewrites the file itself and the pins survive intact.
- **Unreadable, or an app we can't identify** → keep the whole file. Never
  guess.

That middle case is the point of the tool: it's what clears File Explorer's own
history while your pinned folders stay put.

## Modes

Pick one, then hit **Preview** to see exactly what would happen before
committing to anything.

- **Clear recent items, keep pinned ones** — the default, described above.
- **Clear everything, including pinned items** — the blunt approach. Pinned
  Quick Access folders will be lost; the confirmation dialog says so.
- **Leave jump lists alone** — only the loose `.lnk` history.

There's also an optional *Restart Explorer when done*, which helps when a jump
list is locked and gets skipped.

## Known limits

Two, both deliberate:

- A jump-list file's name is a hash of the owning app's AppUserModelID, and the
  hash can't be reversed. Per-entry cleanup therefore only runs for apps whose
  ID is known by name — currently File Explorer, the one that owns Quick
  Access. Any *other* app holding pinned items keeps its whole file rather than
  risking those pins.
- A jump list Explorer has open at that moment reads as unreadable and is kept.
  Running again usually clears it, and *Restart Explorer when done* helps.

## Building

The compiler ships with Windows — no SDK, no NuGet, nothing to download:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /platform:anycpu /optimize+ /win32icon:HistoryGone.ico /resource:HistoryGone.ico,HistoryGone.ico /out:HistoryGone.exe /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll csharp\Program.cs csharp\MainForm.cs csharp\Cleaner.cs csharp\JumpList.cs csharp\CompoundFile.cs csharp\SelfTest.cs csharp\AssemblyInfo.cs
```

Targets .NET Framework 4.8, which is part of Windows 10 and 11. See
[`build.md`](build.md) for the full picture — source layout, the icon pipeline,
and a few traps worth not rediscovering.

## Tests

```
RunTests.exe          # 16 unit tests; redirects %APPDATA% at a temp folder
HistoryGone.exe --selftest   # read-only check against this machine's real jump lists
```

`--selftest` prints the pinned count per jump list, the resolved pinned paths,
and a full dry run. It deletes nothing, and it's the quickest way to confirm the
compound-file reader and the COM interop still work after a change.

## Source layout

| Path | |
| --- | --- |
| `csharp/Cleaner.cs` | the cleanup itself — no UI, drivable headless |
| `csharp/JumpList.cs` | DestList parsing, pin detection, shell COM interop |
| `csharp/CompoundFile.cs` | minimal OLE compound file reader |
| `csharp/MainForm.cs` | WinForms UI, worker thread, log plumbing |
| `csharp/Tests.cs` | test harness for the destructive logic |
| `tools/MakeIcon.cs` | PNG → ICO converter for the app icon |
| `python-reference/` | the original Python implementation, kept as a reference |

`python-reference/` is not the shipped app. It's the same algorithm with 41
unit tests, and the C# compound-file reader was cross-checked against it — both
report identical pinned counts and identical resolved pinned paths.

## License

[MIT](LICENSE)
