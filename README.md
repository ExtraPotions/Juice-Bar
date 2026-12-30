<img src="assets/icon.svg" width="64" height="64" alt="">

# Juice Bar

Battery levels for your Bluetooth devices, right on the Windows 11 taskbar. Each connected device sits in the empty space just left of the notification area (or the clock, on secondary taskbars), with a type icon and a colour-coded level: green, amber at 50% and below, red at 20% and below.

<img src="assets/taskbar.png" width="390" alt="Juice Bar on the Windows 11 taskbar, hovering a device">

- **Hover** a device to see its name, level, and estimated time left or to full once steady change is observed.
- **Click** the taskbar strip to open the flyout (or refresh when flyout is off), **double-click** to open Bluetooth settings, or **drag** to reorder.
- **Right-click** for the tabbed Fluent settings panel (**Devices**, **Display**, **Alerts**, **About**). Changes apply immediately and follow the Windows dark/light theme.

  - **Devices:** toggle each paired device on or off, click its icon to override it inline (earbuds are detected automatically), or reset custom drag order.
  - **Display:** Style (`Ring`, `123`, `%`, `Bar`), Layout (`Side by side`, `Stacked`), Show on (`All`, a specific display, or `Tray`), Backdrop (`Acrylic`, `Mica`, `Solid`), strip opacity (`100%`–`55%`), strip glass plate, and system tray icon (off by default; hides the idle taskbar icon when on).
  - **Alerts:** Low battery alert threshold (`Off`, `10%`–`30%`, default `20%`), click flyout mode (`Compact`, `Settings`, `Off`), full charge alerts, and start with Windows.
  - **About:** the installed version and **Check for updates**. When a newer release is found, **Update** downloads it from this repository's releases, checks its SHA256 against the release's `JuiceBar.exe.sha256`, swaps the exe in place, and restarts. **Release notes** opens the release page.
- Devices are grouped by type (mouse, keyboard, audio, controller) unless reordered, and devices sharing an icon get a small number badge (1, 2, …).
- A device plugged in by USB shows a bolt (green while actively charging, muted when plugged in).
  - Cabled Keychron mice report their live level and charging state over USB.
  - Other devices show their last Bluetooth level, dimmed.
- Additional read-only battery sources: Fractal Scape USB dongle, XInput wireless controllers, Sony DualSense / DualShock 4, and Logitech HID++ 2.0 receivers and USB devices.
- Pauses polling and layout work while the PC is locked or displays are off.
- With nothing connected, a dim Bluetooth icon remains on the taskbar so the menu is always reachable (hidden when the system tray icon is enabled).

Juice Bar reads the battery values Windows already collects (Bluetooth LE battery service and hands-free headsets), so no vendor software is needed. Devices that don't report battery to Windows won't appear.

## Flyout and settings

<img src="assets/flyout.png" width="320" alt="Juice Bar compact click flyout">

<img src="assets/menu.png" width="640" alt="Juice Bar tabbed Fluent settings panel showing Devices and Display tabs">

## Styles

<img src="assets/styles.gif" width="680" alt="Every style (Ring, 123, %, Bar) and layout (Side by side and Stacked), dark and light taskbar">

## Requirements

- Windows 11 x64

Juice Bar is a single native exe of about 4 MB; nothing else needs to be installed.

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

## Verifying a download

Juice Bar is not code signed, so Windows SmartScreen may warn on first run. Every release after 1.9.0 is built by GitHub Actions from this repository and carries a signed build provenance attestation. To check that a download came from that build:

```
gh attestation verify JuiceBar.exe --repo ExtraPotions/Juice-Bar
```

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

Juice Bar works fully offline. It connects to GitHub only when you click **Check for updates** or **Update** on the About tab; it never checks automatically. GitHub then sees your IP address and which version of Juice Bar you run. Juice Bar never sends device names, addresses or battery levels anywhere.

### Data on your PC and uninstalling

Juice Bar keeps its files in `%APPDATA%\JuiceBar`:

- `settings.json`: your settings, plus the Bluetooth address or serial number of each device you turn off, reorder or give its own icon.
- `juicebar.log`: error messages, which can include file paths with your Windows user name. It starts over once it passes 256 KB.

To uninstall, turn off **Start with Windows** on the Alerts tab (or run `JuiceBar.exe --startup off`), click **Exit**, then delete `JuiceBar.exe` and the `%APPDATA%\JuiceBar` folder.

## License

[MIT](LICENSE)
