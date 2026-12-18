# Spotify Dynamic Island (Now Bar for Windows)

Ultra-lightweight, native **C# WPF (.NET)** floating media pill for Windows inspired by Samsung One UI Now Bar & Dynamic Island — with live playback controls, audio-reactive liquid-glass wave timeline, and synced line-by-line lyrics.

Zero Electron, zero WebView2, zero third-party NuGet dependencies, and zero Spotify API credentials required.

## Features
- **Native Windows SMTC Integration:** Event-driven media tracking and playback controls (Play/Pause, Previous, Next, Seek) with zero polling overhead.
- **Synced Line-by-Line Lyrics (LRCLIB):** Fetches synced LRC lyrics from the open-source [LRCLIB](https://lrclib.net/) database with in-memory + local disk caching (`%LocalAppData%\SpotifyDynamicIsland\lyrics_cache`). Works even for tracks that don't show lyrics inside Spotify.
- **Audio-Reactive Liquid-Glass Wave Timeline:** Custom WPF `WavySeekBar` backed by Windows Core Audio (`IAudioMeterInformation`) with auto-gain beat response and 0% CPU when paused or hidden.
- **One UI Now Bar Aesthetic:** Full-bleed blurred album-art backdrop, responsive pill width that adapts smoothly to lyric length, and zero focus-steal (`WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`).
- **Top-Edge Auto-Peek & Notch Pinning:** Hide with `✕`, `Alt + D`, or tray click; hover the top-center of your monitor to peek it down, or click to pin it like a notch.
- **WinUI 3 Fluent Dark Tray Menu:** Toggle Spotify-only mode, collapsed lyrics, auto-hide when paused, lyric sync offset (`-500ms .. +500ms`), monitor selection, and Run at Windows Startup.

## Build & Run
1. Open `SpotifyDynamicIsland.sln` in Visual Studio and press `F5`, or run:
   ```powershell
   dotnet build SpotifyDynamicIsland.sln -c Release
   ```
2. Publish single-file executable (`win-x64`):
   ```powershell
   dotnet publish SpotifyDynamicIsland.csproj -p:PublishProfile=Release-win-x64
   ```

## Disclaimer
This is an independent open-source project and is **not affiliated with, endorsed by, or associated with Spotify AB, Apple Inc., or Samsung Electronics Co., Ltd.** All product names and trademarks belong to their respective owners. Lyrics are fetched dynamically from the third-party open-source [LRCLIB](https://lrclib.net/) API and are not bundled with this software.

## License
[MIT](LICENSE)
