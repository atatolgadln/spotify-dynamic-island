using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as indented JSON under
/// %LocalAppData%\SpotifyDynamicIsland\settings.json and manages the per-user startup registry entry.
/// </summary>
public sealed class SettingsService
{
    private const string AppFolderName = "SpotifyDynamicIsland";
    private const string SettingsFileName = "settings.json";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SpotifyDynamicIsland";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public string SettingsPath { get; }

    public SettingsService()
        : this(null)
    {
    }

    /// <param name="settingsPath">Optional override (used by tests); defaults to %LocalAppData%\SpotifyDynamicIsland\settings.json.</param>
    internal SettingsService(string? settingsPath)
    {
        SettingsPath = string.IsNullOrWhiteSpace(settingsPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppFolderName, SettingsFileName)
            : settingsPath;
    }

    /// <summary>
    /// Reads settings from disk. Missing, unreadable or corrupt files transparently resolve to defaults.
    /// </summary>
    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(SettingsPath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new AppSettings();
            }

            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    /// <summary>
    /// Persists settings as indented JSON. Writes to a temporary file first so an interrupted save
    /// can never leave a partially written settings file behind.
    /// </summary>
    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            var directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var tempPath = SettingsPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsPath, overwrite: true);
        }
        catch
        {
            // Saving settings must never crash the app (e.g. read-only profile or locked file).
        }
    }

    /// <summary>
    /// Adds or removes the per-user "Run" registry entry that launches the app at sign-in.
    /// Failures (permissions, policy, sandboxing) are swallowed so they can never crash the app.
    /// </summary>
    public void ApplyStartupSetting(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                if (!enable)
                {
                    return; // Nothing to remove.
                }

                using var created = Registry.CurrentUser.CreateSubKey(RunKeyPath);
                if (created is null)
                {
                    return;
                }

                WriteRunValue(created);
                return;
            }

            if (!enable)
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
                return;
            }

            WriteRunValue(key);
        }
        catch
        {
            // Startup registration is a convenience; never let it surface as an app failure.
        }

        static void WriteRunValue(RegistryKey runKey)
        {
            var processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                return;
            }

            // Quote the executable path so paths containing spaces launch correctly.
            var command = "\"" + processPath + "\"";
            runKey.SetValue(RunValueName, command, RegistryValueKind.String);
        }
    }
}
