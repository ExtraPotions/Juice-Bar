<img src="assets/icon.svg" width="64" height="64" alt="">

# Juice Bar

Battery levels for your Bluetooth devices, right on the Windows 11 taskbar. Each connected device sits in the empty space just left of the notification area (or the clock, on secondary taskbars), with a type icon and a colour-coded level: green, amber at 50% and below, red at 20% and below.

<img src="assets/taskbar.png" width="360" alt="Juice Bar on the Windows 11 taskbar, hovering the mouse">

- **Hover** a device to see its name and level.
- **Right-click** for the menu. It stays open while you change settings.

  <img src="assets/menu.png" width="222" alt="Right-click menu">

  - **Devices:** turn each device on or off.
  - **Style:** Ring, Number, Percentage or Bar.
  - **Layout:** Side by side, or Stacked (two smaller rows per column).
  - **Show on:** all monitors or a specific display.
  - **Start with Windows:** on or off.
- Devices of the same type get a small number badge (1, 2, …).
- A device plugged in by USB shows a bolt.
  - Cabled Keychron mice report their live level and charging state over USB.
  - Other devices show their last Bluetooth level, dimmed.
- A Fractal Scape headset on its USB dongle reports its level through the dongle.
- With nothing connected, a dim Bluetooth icon remains so the menu is always reachable.

Juice Bar reads the battery values Windows already collects (Bluetooth LE battery service and hands-free headsets), so no vendor software is needed. Devices that don't report battery to Windows won't appear.

## Styles

<img src="assets/styles.png" width="420" alt="Every style and layout, dark and light taskbar">

## Requirements

- Windows 11 x64

Juice Bar is a single native exe of about 3 MB; nothing else needs to be installed.

## Install

1. Download `JuiceBar.exe` from the [latest release](https://github.com/ExtraPotions/Juice-Bar/releases/latest).
2. Put it in a permanent folder (for example `%LOCALAPPDATA%\Programs\JuiceBar`) and run it.

Settings are saved in `%APPDATA%\JuiceBar\settings.json`.

## Build

Needs the .NET 10 SDK and Visual Studio's "Desktop development with C++" workload (for the Native AOT linker).

```
dotnet publish -c Release -o publish
```

The exe lands in `publish\JuiceBar.exe`.

## Command line

| Command | Result |
| --- | --- |
| `JuiceBar.exe --list` | Print devices, taskbars and current settings |
| `JuiceBar.exe --startup on\|off` | Turn start with Windows on or off |
| `JuiceBar.exe --render <file.png>` | Export a sheet of every style in both themes |

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Release builds come only from this repository, built by GitHub Actions on GitHub-hosted runners.
- Every signing request is approved by hand.
- Committers and reviewers: [expDARE](https://github.com/ExtraPotions)
- Approvers: [expDARE](https://github.com/ExtraPotions)

Releases up to 1.8.1 are unsigned.

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

## License

[MIT](LICENSE)
