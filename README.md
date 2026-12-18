<div align="center">

# Spotify Dynamic Island — Now Bar for Windows

**Ultra-lightweight native Windows WPF floating media pill inspired by Samsung One UI Now Bar & Dynamic Island**  
*Synced line-by-line lyrics • Audio-reactive liquid-glass wave timeline • Zero Electron • Zero Spotify API keys*

[![Latest Release](https://img.shields.io/github/v/release/atatolgadln/spotify-dynamic-island?style=for-the-badge&color=1DB954&label=Download)](https://github.com/atatolgadln/spotify-dynamic-island/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue?style=for-the-badge)](LICENSE)
[![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?style=for-the-badge&logo=windows)](https://github.com/atatolgadln/spotify-dynamic-island/releases/latest)
[![Built with .NET](https://img.shields.io/badge/Native-.NET%20WPF-512BD4?style=for-the-badge)](SpotifyDynamicIsland.sln)

<br />

<!-- Drag & drop a 10-second MP4/GIF screen recording into a GitHub issue comment and paste the URL below -->
<!-- <video src="YOUR_DEMO_VIDEO_URL" controls autoplay loop muted width="720"></video> -->

</div>

---

## Why Another Dynamic Island for Windows?

Most existing Windows Dynamic Island apps run inside **Electron / Chromium**, eat 250–500 MB of RAM, stutter during animations, or require messy Spotify developer keys / cookies.

| Feature | Spotify Dynamic Island (This Repo) | Typical Electron Clones |
| :--- | :--- | :--- |
| **Engine** | Pure Native C# WPF (DirectX hardware-accelerated) | Chromium / Electron / WebView2 |
| **Idle / Paused CPU** | **0.0%** (timers & animations stop completely) | Constant background polling |
| **Spotify Setup** | **Zero config** (native Windows SMTC, no API key/cookie) | OAuth / `sp_dc` token required |
| **Synced Lyrics** | Free open-source [LRCLIB](https://lrclib.net/) + local disk cache | Often broken or Spotify-only |
| **Dependencies** | **Zero third-party NuGet packages**, single `.exe` | Large runtime bundle |

---

## Key Features

- **Samsung One UI Now Bar Aesthetic:** Full-bleed blurred album-art glass backdrop fading smoothly into pure obsidian black, with crisp 60/120fps animations and zero focus-steal (`WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`) — safe over games and fullscreen apps.
- **Audio-Reactive Liquid-Glass Wave Timeline:** Custom WPF `WavySeekBar` powered by Windows Core Audio (`IAudioMeterInformation`) with auto-gain beat response — flat glass line when paused, flowing dual-layer ocean wave when playing, click & drag to seek.
- **Synced Line-by-Line Lyrics (LRCLIB):** Automatically fetches synced LRC lyrics with smart fallback matching and local disk caching (`%LocalAppData%\SpotifyDynamicIsland\lyrics_cache`). Works even on tracks that don't show lyrics inside Spotify.
- **Responsive Pill Width:** Dynamically measures each lyric line so short lyrics shrink snugly like a real notch while long lines expand cleanly without awkward truncation.
- **Top-Edge Auto-Peek & Notch Pinning:** Hide anytime with `✕`, `Alt + D`, or tray click; brush the top-center of your monitor to peek it down as a popup, or click to pin it like a notch.
- **WinUI 3 Fluent Dark Tray Menu:** Right-click the tray icon to toggle **Spotify-only vs All Media**, **Collapsed Lyrics**, **Auto-Hide When Paused**, **Lyric Sync Offset** (`-500ms .. +500ms`), **Monitor Selection**, and **Start with Windows**.

---

## Installation

1. Download **`SpotifyDynamicIsland.exe`** from the [**Latest Release**](https://github.com/atatolgadln/spotify-dynamic-island/releases/latest).
2. Double-click to run — no installation or `.NET` runtime required (self-contained `win-x64` binary).
3. *(Optional)* Right-click the tray icon and enable **Windows ile Başlat** (Start with Windows).

> **Note on Windows SmartScreen:** Because this is an unsigned open-source build, Windows SmartScreen may show a warning on first launch (*More info → Run anyway*). Every release binary is built transparently from this source code via [GitHub Actions](.github/workflows/release.yml).

---

## Build from Source

Requires **.NET SDK** (Windows 10/11):

```powershell
# Open in Visual Studio
start SpotifyDynamicIsland.sln

# Or build via CLI
dotnet build SpotifyDynamicIsland.sln -c Release

# Publish single-file executable (win-x64)
dotnet publish SpotifyDynamicIsland.csproj -p:PublishProfile=Release-win-x64
```

---

## Shortcuts & Controls

| Action | Trigger |
| :--- | :--- |
| **Toggle Show / Hide** | `Alt + D` (global hotkey) or **Left-click** tray icon |
| **Top-Edge Peek** | Hover the top-center edge of your monitor when hidden |
| **Pin as Notch** | Click the pill while peeking |
| **Open Settings Menu** | **Right-click** tray icon (WinUI 3 Fluent Dark menu) |

---

## Disclaimer

This is an independent open-source project and is **not affiliated with, endorsed by, or associated with Spotify AB, Apple Inc., or Samsung Electronics Co., Ltd.** All product names and trademarks belong to their respective owners. Lyrics are fetched dynamically from the third-party open-source [LRCLIB](https://lrclib.net/) API and are not bundled with this software.

## License

Licensed under the [MIT License](LICENSE).
