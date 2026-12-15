# OpenQCY Desktop

[![build](https://github.com/rayslan1101/OpenQCY-Desktop/actions/workflows/build.yml/badge.svg)](https://github.com/rayslan1101/OpenQCY-Desktop/actions/workflows/build.yml)
[![release](https://img.shields.io/github/v/release/rayslan1101/OpenQCY-Desktop?display_name=tag&sort=semver)](https://github.com/rayslan1101/OpenQCY-Desktop/releases/latest)
[![license](https://img.shields.io/github/license/rayslan1101/OpenQCY-Desktop)](LICENSE)


> Fork of [GiorgioRafael/OpenQCY-Desktop](https://github.com/GiorgioRafael/OpenQCY-Desktop) with added **QCY H3S** support.

## Download

[![Download for Windows](https://img.shields.io/badge/Download-Windows_10_%7C_11_x64-25c98b?style=for-the-badge&logo=windows11&logoColor=white)](https://github.com/rayslan1101/OpenQCY-Desktop/releases/latest/download/OpenQCY-Desktop-Setup.exe)

Download and run `OpenQCY-Desktop-Setup.exe`. The installer is self-contained, installs only for the current user, and does not require the .NET runtime or administrator access.

[Portable ZIP](https://github.com/rayslan1101/OpenQCY-Desktop/releases/latest/download/OpenQCY-Desktop-win-x64.zip) · [All releases](https://github.com/rayslan1101/OpenQCY-Desktop/releases)

> [!NOTE]
> Community builds are currently unsigned. Windows may show an "Unknown publisher" or Microsoft Defender SmartScreen warning. Verify the download with the release's `SHA256SUMS.txt` file.

OpenQCY Desktop is an open-source Windows controller for QCY earbuds and headphones. Supported models:

| Model | Protocol | Status |
| --- | --- | --- |
| **QCY MeloBuds N70 (HT18)** | QCY A001 command channel | Hardware validated |
| **QCY H3S** | JieLi RCSP on A002 | Full feature set implemented and covered by a simulated-firmware test suite |

> [!IMPORTANT]
> This is an independent community project. It is not affiliated with, endorsed by, or supported by QCY or Dongguan Hele Electronics Co., Ltd. QCY and MeloBuds are trademarks of their respective owners.

[Leia em Português](README.pt-BR.md)

## QCY H3S

The H3S uses a JieLi chipset with a different BLE service (`A002`) and framing than the N70. OpenQCY detects it from its advertised vendor ID (`16764`) and adapts the interface automatically:

- left/right battery (no case card for headphones)
- noise cancellation with the five H3S scenes (adaptive, indoor, commuting, noisy, anti-wind), transparency and normal
- ten-band equalizer (32 Hz–16 kHz) with the seven H3S presets and a custom curve
- single, double and triple tap mapping for each side
- LDAC, dual-device connection and automatic power-off
- local profile reapplied when the H3S reconnects

Controls the H3S does not have (wear detection, game mode, sleep mode, wind detection, prompt volume) are hidden instead of sending guessed commands. Protocol details are in [docs/protocol-research.md](docs/protocol-research.md#qcy-h3s-support).

## Project status

OpenQCY Desktop now has a hardware-backed QCY MeloBuds N70 implementation. On August 3, 2026, the Windows app was validated against vendor ID `23877`, firmware `L 3.0.13 · R 3.0.13`:

- active BLE discovery through QCY manufacturer data (`0x521C`)
- connection to service `A001` and notification-based command responses
- real firmware and left/right/case battery readings
- automatic reconnect from the locally remembered control address, cached Windows GATT service, or the next N70 advertisement
- optional startup with Windows, running silently from the notification area until opened
- English desktop and notification-area interfaces
- state reads for ANC, game mode, sleep mode, LDAC, multipoint, wind detection, prompt volume, and auto power-off
- wear detection enabled and disabled from the desktop UI, followed by device readback
- a local profile that is reapplied when the N70 reconnects

![OpenQCY Desktop settings](docs/screenshots/main.png)

![OpenQCY Desktop notification-area panel](docs/screenshots/tray.png)

Implemented daily controls:

- Left, right, and case battery state
- ANC, transparency, normal mode, and the five real N70 ANC scenes (adaptive, indoor, commuting, noisy, and anti-wind)
- EQ presets and a custom multi-band curve
- Touch gesture mapping
- Wear detection with automatic reapply on reconnect
- LDAC, multipoint, game mode, sleep mode, and wind-noise handling
- Prompt volume and auto power-off

The N70 firmware tested here exposes touch mappings directly and supports the parametric EQ command, but does not expose the legacy `0000000B` preset characteristic. OpenQCY therefore enables custom ten-band curves and only enables direct preset switching when that characteristic is actually available. Not every write path has yet been exercised on every N70 firmware variant; unsupported capabilities stay disabled instead of sending guessed commands.

Firmware flashing, account features, telemetry, ads, and store pages are explicitly out of scope.

## Technology

- C# 14 and .NET 10 LTS
- WinUI 3 / Windows App SDK
- Windows Bluetooth GATT APIs
- MVVM with CommunityToolkit.Mvvm
- Self-contained installer and portable distribution for Windows 10 (version 1809 or newer) and Windows 11

The UI design language is called **OpenQCY Glass**: a Windows-native interpretation of the clarity, depth, large radii, and contextual expansion found in modern Apple interfaces. It uses native WinUI controls and original project assets; it does not ship Apple fonts, icons, or artwork.

## Build

Prerequisites:

- Windows 10 version 1809 (build 17763) or newer, or Windows 11
- .NET 10 SDK
- Inno Setup 6.7 or later (only when building the installer locally)

```powershell
dotnet restore -r win-x64
dotnet build -c Debug -p:Platform=x64 -p:RuntimeIdentifier=win-x64
dotnet run -c Debug -p:Platform=x64 -p:RuntimeIdentifier=win-x64
dotnet test tests/OpenQCY.Desktop.Tests.csproj -c Release
pwsh ./scripts/build-installer.ps1 -Version 1.0.0
```

The GitHub Actions pipeline builds both distributions. Pushing a semantic version tag such as `v1.0.0` publishes the installer, portable ZIP, and checksums to GitHub Releases. See the [release guide](docs/releasing.md), [Architecture](docs/architecture.md), [Protocol research](docs/protocol-research.md), and the [performance baseline](docs/performance.md).

## Safety

OpenQCY Desktop never guesses or brute-forces commands against connected earbuds. A command must have public interoperability evidence or a redacted capture from user-owned hardware, deterministic tests, and a readback/acknowledgement path before it is enabled. See the exact N70 evidence in [Protocol research](docs/protocol-research.md).

## License

[MIT](LICENSE)
