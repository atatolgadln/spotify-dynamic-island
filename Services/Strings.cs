using System;
using System.Globalization;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Lightweight automatic UI localization based on the Windows display language
/// (<see cref="CultureInfo.CurrentUICulture"/>). Uses Turkish when Windows UI
/// is Turkish and defaults to English for all other languages.
/// </summary>
public static class Strings
{
    public static bool IsTurkish { get; } =
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("tr", StringComparison.OrdinalIgnoreCase);

    // MainWindow — idle & fallback text
    public static string WaitingForSpotify => IsTurkish ? "Spotify bekleniyor..." : "Waiting for Spotify...";
    public static string WaitingForMedia => IsTurkish ? "Medya bekleniyor..." : "Waiting for media...";
    public static string UnknownTrack => IsTurkish ? "Bilinmeyen şarkı" : "Unknown track";
    public static string Media => IsTurkish ? "Medya" : "Media";

    // MainWindow — tooltips
    public static string TooltipPrevMedia => IsTurkish ? "Önceki medya kaynağı (kaydır)" : "Previous media source (scroll)";
    public static string TooltipNextMedia => IsTurkish ? "Sonraki medya kaynağı (kaydır)" : "Next media source (scroll)";
    public static string TooltipToggleLyrics => IsTurkish ? "Şarkı sözlerini göster/gizle" : "Show/hide lyrics";
    public static string TooltipShowLyrics => IsTurkish ? "Şarkı sözlerini göster" : "Show lyrics";
    public static string TooltipHideLyrics => IsTurkish ? "Şarkı sözlerini gizle" : "Hide lyrics";
    public static string TooltipHide => IsTurkish ? "Gizle (Alt+D ile tekrar aç)" : "Hide (Alt+D to show again)";
    public static string TooltipShuffle => IsTurkish ? "Karıştır (Shuffle)" : "Shuffle";
    public static string TooltipRepeat => IsTurkish ? "Tekrarla (Repeat)" : "Repeat";

    // TrayMenuWindow — rows & section headers
    public static string Hide => IsTurkish ? "Gizle" : "Hide";
    public static string Show => IsTurkish ? "Göster" : "Show";
    public static string SpotifyOnly => IsTurkish ? "Sadece Spotify" : "Spotify Only";
    public static string LyricsInCollapsed => IsTurkish ? "Küçük Modda Şarkı Sözü" : "Lyrics in Collapsed Mode";
    public static string AutoHideWhenPaused => IsTurkish ? "Duraklatınca Otomatik Gizle" : "Auto-Hide When Paused";
    public static string StartWithWindows => IsTurkish ? "Windows ile Başlat" : "Start with Windows";
    public static string LyricsSync => IsTurkish ? "Söz Senkronu" : "Lyrics Sync";
    public static string Monitor => IsTurkish ? "Monitör" : "Monitor";
    public static string MonitorNumber(int number) => IsTurkish ? $"Monitör {number}" : $"Monitor {number}";
    public static string Exit => IsTurkish ? "Çıkış" : "Exit";

    // TrayMenuWindow — update states
    public static string CheckForUpdates => IsTurkish ? "Güncellemeleri Kontrol Et" : "Check for Updates";
    public static string CheckingUpdates => IsTurkish ? "Kontrol ediliyor..." : "Checking...";
    public static string DownloadingUpdate(int percent) => IsTurkish ? $"İndiriliyor... %{percent}" : $"Downloading... {percent}%";
    public static string UpdateAndRestart => IsTurkish ? "Güncelle ve Yeniden Başlat" : "Update & Restart";
    public static string AppUpToDate => IsTurkish ? "Uygulama Güncel" : "Up to Date";
    public static string NotInstalledVersion => IsTurkish ? "Kurulu sürüm değil" : "Portable build";
    public static string UpdateCheckFailed => IsTurkish ? "Güncelleme kontrol edilemedi" : "Update check failed";

    // TrayMenuWindow — log folder
    public static string OpenLogFolder => IsTurkish ? "Log klasörünü aç" : "Open log folder";

    // TrayMenuWindow — global hotkey
    public static string Hotkey => IsTurkish ? "Kısayol" : "Hotkey";
    public static string HotkeyPressKeys => IsTurkish ? "Tuşa basın..." : "Press keys...";
    public static string HotkeyCancelled => IsTurkish ? "İptal edildi" : "Cancelled";
    public static string HotkeyInvalid => IsTurkish ? "Geçersiz kısayol" : "Invalid hotkey";
    public static string HotkeyConflict => IsTurkish ? "Kısayol çakışması, öncekine dönüldü" : "Hotkey conflict, previous restored";

    // TrayMenuWindow — pill scale & opacity
    public static string PillSize => IsTurkish ? "Boyut" : "Size";
    public static string PillSizeSmall => IsTurkish ? "Küçük" : "Small";
    public static string PillSizeNormal => IsTurkish ? "Normal" : "Normal";
    public static string PillSizeLarge => IsTurkish ? "Büyük" : "Large";
    public static string PillOpacityLabel => IsTurkish ? "Saydamlık" : "Opacity";
    public static string PillOpacityPercent(int percent) => IsTurkish ? $"%{percent}" : $"{percent}%";

    // TrayMenuWindow — lyrics fallback toggle
    public static string UseNetEaseFallback => IsTurkish ? "NetEase yedeği" : "NetEase fallback";
    public static string UseNetEaseFallbackTooltip => IsTurkish ? "LRCLIB bulunamadığında NetEase'den dene" : "Try NetEase when LRCLIB has no lyrics";

    // MainWindow — volume HUD
    public static string VolumePercent(int percent) => IsTurkish ? $"Ses: %{percent}" : $"Volume: {percent}%";
}
