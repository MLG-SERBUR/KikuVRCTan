# KikuVRCTan DeskBand (prototype, `taskbar-deskband` branch)

Latest incoming translation inside the taskbar itself, reserving real
taskbar space instead of floating over the desktop.

## Requirements

- ExplorerPatcher with **Taskbar style: Windows 10**. Windows 11's
  taskbar removed DeskBand support; the Windows 10 taskbar (native or
  ExplorerPatcher's) still hosts them.
- .NET Framework 4.8 (ships with Windows). The band is one ~16 KB DLL,
  no runtime install, no other dependencies.
- KikuVRCTan running: the band reads the host's `kiku-feed`
  memory-mapped channel and shows the latest incoming entry
  (original over translation when the desktop overlay's show-original
  setting is on, live interim dimmed, idle shows `KikuVRCTan`).

## Build

```powershell
dotnet build KikitanTranslator.DeskBand -c Release
# -> KikitanTranslator.DeskBand/bin/Release/net48/KikuVRCTan.DeskBand.dll
```

## Install (per-user, no admin)

Copy `KikuVRCTan.DeskBand.dll` somewhere stable (next to
`KikuVRCTan.exe` works; the registration stores the absolute path),
then from that folder:

```powershell
.\install-deskband.ps1
```

Right-click the taskbar -> **Toolbars** -> **KikuVRCTan**. If it is
missing, open the menu a second time; if still missing, restart
Explorer. Unlock the taskbar to drag the band's width/position.

Machine-wide fallback (elevated): `regasm /codebase KikuVRCTan.DeskBand.dll`
with the 64-bit regasm from
`%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\`.

## Uninstall

Disable the toolbar first, then:

```powershell
.\uninstall-deskband.ps1
```

Restart Explorer to unload the DLL (it stays loaded, and the file
locked, until then — this also means app updates cannot replace the
DLL while the band is enabled).

## Known unknowns (why this is a branch)

- Per-user (HKCU) category registration is unproven with
  ExplorerPatcher's taskbar; the elevated regasm route is the known
  one. Test per-user first.
- Transparent background: the control paints text only. If the
  taskbar's acrylic does not show through, it needs a sampled/theme
  background color instead.
- The DLL loads into Explorer: a crash there is an Explorer crash.
  The code is deliberately small and swallows its own exceptions,
  but it has not run on a real taskbar yet.
- Not in the portable zip, no settings UI, no addon-pack wiring yet.
  Width is manual (drag with taskbar unlocked).
