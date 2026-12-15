# LibreHaptics Player

> **Beta Release:** Pre-1.0 release for Meta Quest, Linux, and Windows. Expect iterative fixes and polish before `v1.0.0`.

Open-source haptic app and mod manager for **Meta Quest Standalone VR**, **Linux**, and **Windows** that works across different haptic vests and accessories.

[![Latest Release](https://img.shields.io/github/v/release/LibreHaptics/LibreHaptics?style=for-the-badge&label=Release)](https://github.com/LibreHaptics/LibreHaptics/releases/latest) [![BuyMeACoffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-ffdd00?style=for-the-badge&logo=buy-me-a-coffee&logoColor=black)](https://buymeacoffee.com/weavr) [![Discord](https://img.shields.io/badge/Discord-%237289DA.svg?style=for-the-badge&logo=discord&logoColor=white)](https://discord.gg/rcnSCGr6tx) [![License: MIT OR Apache-2.0](https://img.shields.io/badge/License-MIT%20OR%20Apache--2.0-orange?style=for-the-badge)](LICENSE-MIT)

---

## Supported Hardware

- **TrueGear Vest (Bluetooth):** 40 torso vibration motors, Left/Right Arm EMS bands, intensity sliders, and live battery status.
- **bHaptics TactSuit X40 / X16 (Air) & Tactosy Arms L/R (Bluetooth):** Automatic X40/X16 detection with manual model selector, live intensity sliders, auto-reconnect, and battery status.
- **Future hardware:** Built to support additional devices (OWO Skin Wi-Fi support is prepared in code and waiting for real-hardware testing before being enabled in the UI).

## Key Features

- **Lightweight Background Runtime:** Keeps haptics running in the background during gameplay with minimal overhead on Quest and Desktop (`--minimized` tray mode and `--headless` daemon mode on PC).
- **Native & PC Game Support:** Works with native LibreHaptics mods across Quest and PC, plus built-in CS2 Game State Integration on Desktop.
- **Audio-to-Haptics:** Turns game or system audio into haptic feedback for games without a mod, with 6 modes, front/back balance, 4-band EQ, and auto-pause when a mod takes over.
- **In-App Game & Mod Library:** Browse, install, verify, and update mods and haptic profiles directly on your headset or PC via [LibreHaptics-Catalog](https://github.com/LibreHaptics/LibreHaptics-Catalog).
- **EMS Safety Limits (Software):** Built-in software output ceilings, automatic timeout shutoff, anti-tetanus rest timer, and an instant **STOP / START** button (with global `Ctrl+Alt+Shift+Escape` hotkey on PC).

## Installation

### Meta Quest (Standalone APK)
1. Download `LibreHapticsPlayerLite-*-arm64.apk` from **[GitHub Releases](https://github.com/LibreHaptics/LibreHaptics/releases/latest)**.
2. Verify the checksum against the accompanying `.sha256` file (optional).
3. Install on Meta Quest via SideQuest or ADB:
   ```bash
   adb install -r LibreHapticsPlayerLite-*-arm64.apk
   ```
4. Launch **LibreHaptics Player Lite** from *Unknown Sources* on Quest and grant Bluetooth / Notification permissions when prompted.

### Linux (Desktop)
1. Download `LibreHaptics-*-x86_64.AppImage` or `LibreHaptics-*-linux-x64.tar.gz` from **[GitHub Releases](https://github.com/LibreHaptics/LibreHaptics/releases/latest)**.
2. Make the AppImage executable and run it:
   ```bash
   chmod +x LibreHaptics-*-x86_64.AppImage
   ./LibreHaptics-*-x86_64.AppImage
   ```
   If using the `.tar.gz` archive, extract it and optionally run `./install-desktop-entry.sh` to add a launcher icon.

### Windows (Desktop)
1. Download `LibreHaptics-*-win-x64.zip` from **[GitHub Releases](https://github.com/LibreHaptics/LibreHaptics/releases/latest)**.
2. Extract the archive and run `LibreHaptics.exe`.

## Building from Source

### Prerequisites
- **.NET 8 SDK** (required for all Desktop builds and unit tests)
- For Meta Quest APK builds only: Android workload (`dotnet workload install android`), **JDK 17** (`JAVA_HOME`), and **Android SDK** (`ANDROID_HOME`, platform `android-34` + `build-tools;34.0.0`)

### Run Unit Tests
```bash
dotnet test tests/LibreHaptics.Player.Tests/LibreHaptics.Player.Tests.csproj -p:ProduceReferenceAssembly=false
```

### Build Desktop Packages (Linux & Windows)
```bash
# Linux (.tar.gz and .AppImage) with optional headless smoke test
./build-linux.sh --smoke-test

# Windows portable .zip (PowerShell on Windows, or ./build-windows.sh cross-build on Linux)
./build-windows.ps1 -Configuration Release

# Build all targets locally
./build-all.sh
```

### Build Release APK (Meta Quest ARM64)
```bash
./build-quest-apk.sh Release
```

To sign with your own release keystore, pass `LH_KEYSTORE_*` environment variables:
```bash
LH_KEYSTORE_PATH=/path/to/release.keystore \
LH_KEY_ALIAS=librehaptics \
LH_KEYSTORE_PASS='<store-pass>' \
LH_KEY_PASS='<key-pass>' \
./build-quest-apk.sh Release
```

## Architecture Overview

```text
src/
├── LibreHaptics.Common/               # 64-byte ABI (LH_EventPacket), SHM structs, TCS coordinates
├── LibreHaptics.Core.LHFX/            # .lhfx / .lhfxpack models & binary/JSON serialization
├── LibreHaptics.Loom/                 # H-VBAP spatial solver & actuator topology definitions
├── LibreHaptics.Creator.Converters/   # Legacy .tact / .owo / TrueGear -> .lhfx converters
├── LibreHaptics.HAL/                  # Hardware bridges, Peak-Hold latch, BLE writer schedule
├── LibreHaptics.HAL.Android/          # Native Android BLE drivers (TrueGear & bHaptics)
├── LibreHaptics.HAL.Linux/            # BlueZ D-Bus BLE, PulseAudio loopback, hotkeys, autostart
├── LibreHaptics.HAL.Windows/          # WinRT BLE, WASAPI loopback, Steam discovery, hotkeys
├── LibreHaptics.Loom.Lite/            # Adaptive DSP clock, mixer, SafetyGuard, Audio-to-Haptics
├── LibreHaptics.Ingress.Lite/         # Shared Memory (128 KB ABI), UDP, and emulator ingress servers
├── LibreHaptics.Player.Core/          # Shared runtime host, config store, catalog, mod installers
├── LibreHaptics.Player.UI/            # Shared Avalonia UI views, viewmodels, and live vest matrix
├── LibreHaptics.Player.Desktop/       # Linux & Windows Desktop app (--minimized, --headless, --estop)
└── LibreHaptics.Player.Quest/         # Meta Quest Avalonia app + :loom_service ForegroundService
tests/
└── LibreHaptics.Player.Tests/         # xUnit test suite (196 tests)
```

## License

Dual-licensed under **[MIT](LICENSE-MIT)** or **[Apache-2.0](LICENSE-APACHE)** at your option.

## Disclaimer

LibreHaptics is an independent, community-driven open-source project. It is not affiliated with, endorsed by, certified by, or in any way officially connected with bHaptics, TrueGear, OWO, Meta, or any other hardware or game manufacturer.

**Hardware & EMS Safety:** Use this software and any connected haptic or electrical muscle stimulation (EMS) hardware at your own risk. Always follow your device manufacturer's safety guidelines (do not use EMS if you have a pacemaker, implanted medical device, heart condition, epilepsy, or other medical contraindications).
