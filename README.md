<div align="center">

# Spotify Dynamic Island — One UI Now Bar for Windows

A native, hardware-accelerated Windows floating media pill inspired by Samsung One UI 7/8 Now Bar & Dynamic Island.

Per-app WASAPI Process Loopback FFT aurora waves • Synced line-by-line lyrics • Multi-session switcher • Auto-updates • Zero Electron

[![Latest Release](https://img.shields.io/github/v/release/atatolgadln/spotify-dynamic-island?style=for-the-badge&color=1DB954&label=Download&cacheSeconds=300)](https://github.com/atatolgadln/spotify-dynamic-island/releases/latest)
[![Windows x64](https://img.shields.io/badge/Windows-10%20%2F%2011%20(x64)-0078D6?style=for-the-badge&logo=windows)](https://github.com/atatolgadln/spotify-dynamic-island/releases/latest)
[![Windows arm64](https://img.shields.io/badge/Windows-10%20%2F%2011%20(arm64)-0078D6?style=for-the-badge&logo=windows)](https://github.com/atatolgadln/spotify-dynamic-island/releases/latest)
[![.NET WPF](https://img.shields.io/badge/Native-.NET%20WPF-512BD4?style=for-the-badge)](SpotifyDynamicIsland.sln)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue?style=for-the-badge)](LICENSE)

<br />

<img src="Assets/demo.gif" alt="Spotify Dynamic Island Demo" width="800" />

</div>

---

## Why This Exists

Most Windows Dynamic Island clones wrap **Electron / Chromium**, burn 250–500 MB of RAM, animate fake sine waves, or ask for fragile Spotify developer keys / browser cookies.

| Feature | Spotify Dynamic Island | Typical Electron Clones |
| :--- | :--- | :--- |
| **Engine** | Native C# WPF (DirectX hardware-accelerated) | Chromium / Electron / WebView2 |
| **Audio Reactivity** | **True per-app Process Loopback + 1024-pt FFT** (isolates Spotify/app audio from Discord, games & notifications) | Fake sine animation or global system peak |
| **Idle / Paused CPU** | **~0.0%** (capture thread & timers sleep automatically) | Constant background polling |
| **Spotify Setup** | **Zero config** (Windows SMTC — no API key, no login, no `sp_dc` cookie) | OAuth / developer app / cookies |
| **Synced Lyrics** | [LRCLIB](https://lrclib.net/) primary with [NetEase Cloud Music](https://music.163.com/) fallback + local disk cache (`%LocalAppData%\SpotifyDynamicIsland\lyrics_cache`) | Paid, broken, or Spotify-only |
| **Updates** | Seamless **Velopack** delta auto-updates | Manual re-downloads |
| **Architectures** | **win-x64** and **win-arm64** self-contained installers | Often x64-only or bloated |

---

## Highlights

- **3-Layer Luminous Aurora Wave (Expanded + Collapsed):** Custom 60fps WPF `WavySeekBar` and `MiniWaveEqualizer` rendered with an HSL-derived 3-layer aurora palette (`deep`, `+22° warm`, `+8° highlight`) and a circular ring thumb.
- **Real Per-App Process Loopback + Pure C# FFT:** Uses Windows 10 21H1+ / Windows 11 `ActivateAudioInterfaceAsync` (`VAD\Process_Loopback`) with an in-place 1024-sample Radix-2 FFT — no external audio libraries. Splits **Bass (kick)**, **Mid (vocals)**, **High (shimmer)**, and **BeatPunch** with dynamic headroom so quiet parts stay visible and loud choruses never pin flat at the ceiling. Automatically falls back to per-session meter → global meter if unsupported.
- **Multi-Media Session Switcher:** Works with **Spotify** (Win32 & Microsoft Store) plus browsers and system media players. Switch active sessions with mouse-wheel scroll or header arrows with One UI slide/scale transitions, with Spotify-first auto-priority.
- **Synced Line-by-Line Lyrics:** Pulls timestamped LRC lyrics from [LRCLIB](https://lrclib.net/) (primary) with [NetEase Cloud Music](https://music.163.com/) fallback, cached locally (`%LocalAppData%\SpotifyDynamicIsland\lyrics_cache`), including adjustable sync offset (`-500ms .. +500ms`).
- **One-Click Launch Spotify Minimized:** Clicking Play while idle launches Spotify minimized in the background and starts playback automatically.
- **Game & Fullscreen Safe:** Uses `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` so hovering or clicking never steals focus from games or active windows.
- **Top-Edge Auto-Peek & Fluent Tray Menu:** Hide with `✕`, `Alt + D`, or tray click; brush the top-center monitor edge to peek, click to pin. Right-click the tray icon for **Spotify-only vs All Media**, **Collapsed Lyrics**, **Auto-Hide When Paused**, **Monitor Selection**, and **Start with Windows**.

---

## Shortcuts & Controls

| Action | Trigger |
| :--- | :--- |
| **Toggle Show / Hide** | `Alt + D` (global hotkey) or **Left-click** tray icon |
| **Top-Edge Peek** | Hover the top-center edge of your monitor when hidden |
| **Pin as Notch** | Click the pill while peeking |
| **Switch Media Session** | **Scroll wheel** over the pill or click `‹` / `›` in the header |
| **Seek Track** | Click or drag anywhere along the aurora seek bar |
| **Open Settings Menu** | **Right-click** tray icon |

### Phase 4 Features

- **Configurable hotkey:** Customize the global toggle shortcut beyond `Alt + D` in Settings → Hotkey.
- **`Ctrl + Scroll` volume control:** Hold `Ctrl` and scroll the mouse wheel over the pill to adjust system volume.
- **Pill size & opacity:** Adjust the pill dimensions and transparency via the tray settings menu.
- **LRCLIB-only toggle:** Fetch lyrics from LRCLIB only, disabling the NetEase Cloud Music fallback in Settings → Lyrics.

---

## Installation

1. Download **`SpotifyDynamicIsland-win-Setup.exe`** from the [**Latest Release**](https://github.com/atatolgadln/spotify-dynamic-island/releases/latest).
   - Available for **win-x64** and **win-arm64** architectures.
2. Run the installer — no `.NET` runtime required (self-contained with automatic delta updates via Velopack).
3. *(Optional)* Right-click the tray icon to enable **Start with Windows**.

> **Windows SmartScreen note:** Because this is an unsigned indie open-source project, SmartScreen may prompt on first run (*More info → Run anyway*). Every installer is built transparently from this repository via [GitHub Actions](.github/workflows/release.yml).

---

## Privacy

This application collects **no telemetry** and **no personal data**. The only information sent externally is the **currently playing track's title and artist** to [LRCLIB](https://lrclib.net/) (primary) to fetch synchronized lyrics. An optional fallback to [NetEase Cloud Music](https://music.163.com/) is available but can be disabled in tray settings → lyrics. All lyrics caching occurs locally at `%LocalAppData%\SpotifyDynamicIsland\lyrics_cache`; nothing is bundled or sent implicitly.

---

## Build from Source

Requires **.NET 10 SDK** on Windows 10/11:

```powershell
# Build
dotnet build SpotifyDynamicIsland.sln -c Release

# Publish self-contained win-x64
dotnet publish SpotifyDynamicIsland.csproj -c Release -r win-x64 --self-contained true -o publish-x64

# Publish self-contained win-arm64
dotnet publish SpotifyDynamicIsland.csproj -c Release -r win-arm64 --self-contained true -o publish-arm64
```

---

## Disclaimer

Independent open-source project — **not affiliated with, endorsed by, or associated with Spotify AB, Apple Inc., or Samsung Electronics Co., Ltd.** Lyrics are fetched dynamically from the open-source [LRCLIB](https://lrclib.net/) API (primary) with [NetEase Cloud Music](https://music.163.com/) fallback, cached locally (`%LocalAppData%\SpotifyDynamicIsland\lyrics_cache`); none are bundled.

## License

Licensed under the [MIT License](LICENSE).