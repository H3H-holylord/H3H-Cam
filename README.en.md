![H3H Cam](docs/banner.svg)

# H3H Cam · 5.0.8 CineAtelier Studio

[Русский](README.md) · **English**

[![Release](https://img.shields.io/badge/release-v5.0.8-46DFB5?style=flat-square)](https://github.com/H3H-holylord/H3H-Cam/releases/latest)
[![Smart Installer](https://img.shields.io/badge/Setup.exe-233%20KB-2B6CB0?style=flat-square)](https://github.com/H3H-holylord/H3H-Cam/releases/latest/download/H3H-Cam-Setup.exe)
[![Platform](https://img.shields.io/badge/Windows%2010%2F11%20x64%20%2B%20Android%208%2B-1E293B?style=flat-square)](https://github.com/H3H-holylord/H3H-Cam/releases/latest)
[![License](https://img.shields.io/badge/license-GPL--3.0-green?style=flat-square)](LICENSE)

**H3H Cam** is a free, open-source app that turns any Android phone into a **studio webcam and 48 kHz microphone** for Windows, OBS Studio, Discord, Zoom, Telegram, and video recording.

No watermarks, no subscriptions, no resolution or 60 FPS paywalls. All camera, color, focus, and audio controls live in the Windows client while the phone hardware-encodes video (`H.264` / `HEVC`).

> **[⬇ Download Smart Installer `H3H-Cam-Setup.exe` (233 KB)](https://github.com/H3H-holylord/H3H-Cam/releases/latest/download/H3H-Cam-Setup.exe)** · **[📱 Android APK 5.0.8](https://github.com/H3H-holylord/H3H-Cam/releases/download/v5.0.8/H3H-Cam-5.0.8.apk)** · **[📦 Latest Release](https://github.com/H3H-holylord/H3H-Cam/releases/latest)** · **[📖 Quick Start](docs/QUICKSTART.en.md)** · **[🐞 Report an Issue](https://github.com/H3H-holylord/H3H-Cam/issues)**

---

## Highlights

- **Smart Modular Installer (`233 KB`) & `1.7 MB` Delta Updates**: `H3H-Cam-Setup.exe` runs natively on Windows 10/11 without .NET 8 or admin rights. Heavy runtimes (`FFmpeg`, `.NET 8 + DirectML`, `ADB`, `AI model`) are downloaded once with **SHA256** verification; future app updates via the in-app **`⬇ UPDATE`** button download only **~1.7 MB** instead of 262 MB.
- **Smooth 60 FPS & GPU Hardware Decoding**: phone hardware encoding (`H.264` / `HEVC`) up to QHD/4K and 60 FPS, `-hwaccel auto` GPU decoding on Windows, direct `pipe:0` pipeline with clean IDR resync and zero latency drift under gaming load.
- **USB or Cable-Free Wi-Fi (No USB Debugging Required)**: pair via **Wi-Fi QR code** or LAN **FIND** (with `TRANSPORT_WIFI` socket binding to bypass active phone VPNs and built-in Wi-Fi APK sharing), or connect via **USB (ADB)** / **USB Direct (AOA)**.
- **Cinema Tools Built In (CineAtelier Studio)**:
  - **GPU 3D LUT (`.cube`)** + built-in film looks (`Kodak 2383`, `ARRI Warm`, `Nordic Clean`), live **Waveform / RGB Parade / Histogram**, **False Color**, **Focus Peaking**, **Zebra**, and smooth **A↔B Focus Pull**.
  - **Hardware AI Background (DirectML `u2netp`)**: portrait bokeh, studio spotlight, custom wallpaper, and **transparent Alpha background** for OBS via Spout2 without a green screen.
  - **4K GPU Super Resolution**, **Auto-Framing** face tracking, **Smart Privacy Slate**, **OBS WebSocket v5** (ON-AIR Tally border, scene eco-throttling), **Multi-Cam (`+ Camera #2`)**, **Cine Rig / Nordic Atelier** themes, and an always-on-top **Mini Controller**.
- **48 kHz / 16-bit PCM Phone Microphone**: streams phone audio over USB and Wi-Fi with noise suppression, `-24…+24 dB` gain, `0…500 ms` delay sync, live VU meter, Windows device routing, and `.mp4` recording.
- **Camera1 / Camera2 API Selector & One-Click Diagnostics**: switch between `Camera2` and `Original Camera1 (60 FPS)` on devices with vendor FPS locks, plus anonymized one-click Camera2/CamX/CHI diagnostics sharing.

---

## What's New in 5.0.8

- **GPU Decoding (`-hwaccel auto`) & Full 60 FPS Preview**: removed single-threaded `-thread_type slice` bottleneck on high-bitrate HEVC, restored smooth 60 FPS preview rendering, and optimized `CubeLut3D` & `PreviewSampler.SampleNv12`.
- **Zero P-Frame Corruption on `pipe:0`**: replaced `DropOldest` on compressed access units with clean IDR resync and automatic queue flush on incoming keyframes.
- **Smart Modular Installer & Delta OTA (`1.7 MB`)**: SHA256 module verification, automatic detection/migration of existing Portable installs, optional `AI` and `FFplay` modules, and built-in self-repair.
- **Multi-Phone Picker & ADB Auto-Recovery**: populates the device dropdown even when 2+ USB phones are attached and automatically recovers from `protocol fault / connection reset` ADB daemon crashes.

---

## Downloads

| File | Size | Description |
|---|---:|---|
| [**`H3H-Cam-Setup.exe`** — Recommended](https://github.com/H3H-holylord/H3H-Cam/releases/latest/download/H3H-Cam-Setup.exe) | 233 KB | **Smart Windows 10/11 Installer**: SHA256-verified modular setup; future updates download only **~1.7 MB** |
| [**`H3H-Cam-5.0.8.apk`**](https://github.com/H3H-holylord/H3H-Cam/releases/download/v5.0.8/H3H-Cam-5.0.8.apk) | 5.1 MB | **Android 8.0+** companion app (also installable via ADB from Setup or via Wi-Fi QR) |
| [Full Offline `Portable.zip` (v5.0.5)](https://github.com/H3H-holylord/H3H-Cam/releases/download/v5.0.5/H3H-Cam-5.0.5-Portable.zip) | 262 MB | All-in-one offline bundle (can be delta-updated to 5.0.8 in 1 click via `⬇ UPDATE`) |
| [`SHA256SUMS.txt`](https://github.com/H3H-holylord/H3H-Cam/releases/download/v5.0.8/SHA256SUMS.txt) · [`update-manifest.json`](https://github.com/H3H-holylord/H3H-Cam/releases/download/v5.0.8/update-manifest.json) | — | Release checksums and modular update manifest |

---

## Quick Start

1. Download and run **[H3H-Cam-Setup.exe](https://github.com/H3H-holylord/H3H-Cam/releases/latest/download/H3H-Cam-Setup.exe)** — choose a folder and click **Install** (pointing it at an existing Portable folder reuses existing `FFmpeg`/`ADB`/`AI` files automatically).
2. Install **`H3H-Cam-5.0.8.apk`** on your phone and grant **Camera** and **Microphone** permissions.
3. **Wi-Fi (no cable / no USB debugging)**: open `H3H Cam` on your phone on the same LAN → click **QR / Wi-Fi Auto-Discovery** or **Wi-Fi → FIND → START**.
   **USB**: connect a data cable with USB debugging enabled → **USB → FIND → START**.
4. Enable **Virtual Camera** for Discord/Zoom/browsers or **Spout2** for zero-overhead OBS Studio capture.

Full guide: [docs/QUICKSTART.en.md](docs/QUICKSTART.en.md) · Build from source: [docs/BUILD.md](docs/BUILD.md).

**License: GPL-3.0.** Third-party notices: [THIRD_PARTY.md](THIRD_PARTY.md).  
Created by **[H3H / HolyLord](https://github.com/H3H-holylord)**.
