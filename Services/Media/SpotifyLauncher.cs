using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace SpotifyDynamicIsland.Services;

public sealed partial class MediaService
{
    // ---- Spotify launch helpers -------------------------------------------

    private static Process[] GetSpotifyProcesses()
    {
        try
        {
            return Process.GetProcessesByName("Spotify");
        }
        catch
        {
            return Array.Empty<Process>();
        }
    }

    private static GlobalSystemMediaTransportControlsSession? FindSpotifySession(
        GlobalSystemMediaTransportControlsSessionManager? manager)
    {
        if (manager is null)
        {
            return null;
        }

        try
        {
            var sessions = manager.GetSessions();
            if (sessions is null || sessions.Count == 0)
            {
                return null;
            }

            GlobalSystemMediaTransportControlsSession[] all = sessions.ToArray();
            foreach (var s in all)
            {
                if (IsSpotifySession(s))
                {
                    return s;
                }
            }

            // Some Spotify builds (typically the Store/MSIX client) report a
            // SourceAppUserModelId that does not contain "spotify"; match on the
            // well-known SMTC app-id tokens instead (e.g. "SpotifyAB.SpotifyMusic_...").
            foreach (var s in all)
            {
                try
                {
                    string appId = s.SourceAppUserModelId ?? string.Empty;
                    if (appId.Contains("spotify", StringComparison.OrdinalIgnoreCase) ||
                        appId.Contains("account_prod@microsoft.com", StringComparison.OrdinalIgnoreCase))
                    {
                        return s;
                    }
                }
                catch
                {
                    // Session may be invalid.
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<GlobalSystemMediaTransportControlsSession?> WaitForSpotifySessionAsync(TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (_disposed)
            {
                return null;
            }

            var session = FindSpotifySession(_sessionManager);
            if (session is not null)
            {
                return session;
            }

            try
            {
                await Task.Delay(SpotifySessionPollInterval).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        return _disposed ? null : FindSpotifySession(_sessionManager);
    }

    /// <summary>
    /// Launches Spotify minimized via the first available path:
    /// 1) %APPDATA%\Spotify\Spotify.exe --minimized (classic desktop install)
    /// 2) %LOCALAPPDATA%\Microsoft\WindowsApps\Spotify.exe (Store alias)
    /// 3) spotify: URI
    /// </summary>
    private static Task<bool> LaunchSpotifyMinimizedAsync()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] candidates =
        {
            string.IsNullOrWhiteSpace(appData)
                ? string.Empty
                : Path.Combine(appData, "Spotify", "Spotify.exe"),
            string.IsNullOrWhiteSpace(localAppData)
                ? string.Empty
                : Path.Combine(localAppData, "Microsoft", "WindowsApps", "Spotify.exe"),
        };

        // 1) Classic desktop install.
        string desktopExe = candidates[0];
        if (!string.IsNullOrEmpty(desktopExe) && File.Exists(desktopExe))
        {
            if (TryStartSpotifyProcess(desktopExe, "--minimized"))
            {
                return Task.FromResult(true);
            }
        }

        // 2) Microsoft Store alias.
        string storeExe = candidates[1];
        if (!string.IsNullOrEmpty(storeExe) && File.Exists(storeExe))
        {
            if (TryStartSpotifyProcess(storeExe, string.Empty))
            {
                return Task.FromResult(true);
            }
        }

        // 3) spotify: URI through the shell.
        return Task.FromResult(TryStartSpotifyUri());
    }

    private static bool TryStartSpotifyProcess(string exePath, string arguments)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Minimized,
            };
            System.Diagnostics.Process.Start(info);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryStartSpotifyUri()
    {
        // Start from the shell so the registered spotify: protocol handler launches.
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = "spotify:",
                UseShellExecute = true,
            };
            System.Diagnostics.Process.Start(info);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Briefly watches for the Spotify main window to appear and minimizes it with
    /// <c>ShowWindow(SW_SHOWMINNOACTIVE)</c> so Store/URI launches that ignore
    /// <c>--minimized</c> do not pop up in front of the user. Uses the first matching
    /// process handle so Win32 calls can be made directly.
    /// </summary>
    private static async Task MinimizeSpotifyWindowsForStartupAsync(CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (stopwatch.Elapsed < SpotifyWindowMinimizeWatchDuration && !cancellationToken.IsCancellationRequested)
            {
                // Re-scan every tick: the Spotify window may appear some time after the
                // process starts, and a Store/URI launch can create it late.
                TryMinimizeSpotifyWindows();

                try
                {
                    await Task.Delay(SpotifyWindowMinimizePollInterval, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
        catch
        {
            // Best effort only.
        }
    }

    /// <summary>
    /// Minimizes every visible top-level window owned by a Spotify process using
    /// SW_SHOWMINNOACTIVE (7), without stealing focus. Falls back to enumerating
    /// windows by process id for Store/MSIX clients whose MainWindowHandle is 0.
    /// </summary>
    private static bool TryMinimizeSpotifyWindows()
    {
        var processes = GetSpotifyProcesses();
        if (processes.Length == 0)
        {
            return false;
        }

        try
        {
            var processIds = new HashSet<int>();
            foreach (var process in processes)
            {
                try
                {
                    processIds.Add(process.Id);
                }
                catch
                {
                    // Process may have exited.
                }
            }

            bool minimizedAny = false;

            foreach (var process in processes)
            {
                try
                {
                    nint hwnd = process.MainWindowHandle;
                    if (hwnd != 0 && IsWindowVisible(hwnd))
                    {
                        ShowWindow(hwnd, SW_SHOWMINNOACTIVE);
                        minimizedAny = true;
                    }
                }
                catch
                {
                    // Process may have exited; the EnumWindows pass below still covers it.
                }
            }

            // EnumWindows fallback: catches Store/MSIX windows with no MainWindowHandle
            // and secondary windows that belong to the Spotify process tree.
            try
            {
                EnumWindows((hWnd, _) =>
                {
                    try
                    {
                        if (hWnd == 0 || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        if (IsWindowMinimized(hWnd))
                        {
                            return true;
                        }

                        GetWindowThreadProcessId(hWnd, out uint windowPid);
                        if (processIds.Contains((int)windowPid))
                        {
                            ShowWindow(hWnd, SW_SHOWMINNOACTIVE);
                            minimizedAny = true;
                        }
                    }
                    catch
                    {
                        // Keep enumerating.
                    }

                    return true;
                }, IntPtr.Zero);
            }
            catch
            {
                // Enumeration is best effort.
            }

            return minimizedAny;
        }
        finally
        {
            foreach (var process in processes)
            {
                try { process.Dispose(); } catch { }
            }
        }
    }

    private static bool IsWindowMinimized(nint hWnd)
    {
        try
        {
            return IsIconic(hWnd);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TryPlayOnSessionAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            if (IsSessionPlaying(session))
            {
                return true;
            }

            // Preferred: TryPlay (does not pause something that is already playing).
            bool ok = await session.TryPlayAsync().AsTask().ConfigureAwait(false);
            if (!ok)
            {
                // Fallback: toggle.
                ok = await session.TryTogglePlayPauseAsync().AsTask().ConfigureAwait(false);
            }

            return ok;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Delivers an app-command media key (WM_APPCOMMAND) to the Spotify main window.
    /// Used only when Spotify is already running but its SMTC session has not
    /// registered: APPCOMMAND_MEDIA_PLAY wakes the client. If Spotify is already
    /// playing, the play/pause command is sent instead and immediately followed by
    /// a play command so the pause is undone after one command interval.
    /// </summary>
    private static async Task<bool> TrySendMediaCommandToSpotifyAsync()
    {
        try
        {
            nint hwnd = FindSpotifyMainWindowHandle();
            if (hwnd == 0)
            {
                return false;
            }

            bool wasPlaying = false;
            try
            {
                var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().ConfigureAwait(false);
                var existing = FindSpotifySession(manager);
                wasPlaying = existing is not null && IsSessionPlaying(existing);
            }
            catch
            {
                // If we cannot tell, assume not playing and just send PLAY.
            }

            // APPCOMMAND_MEDIA_PLAY_PAUSE = 14, APPCOMMAND_MEDIA_PLAY = 46.
            const int APPCOMMAND_MEDIA_PLAY_PAUSE = 14;
            const int APPCOMMAND_MEDIA_PLAY = 46;

            if (wasPlaying)
            {
                SendAppCommand(hwnd, APPCOMMAND_MEDIA_PLAY_PAUSE);
                await Task.Delay(SpotifyAppCommandInterval).ConfigureAwait(false);
                SendAppCommand(hwnd, APPCOMMAND_MEDIA_PLAY);
                return true;
            }

            return SendAppCommand(hwnd, APPCOMMAND_MEDIA_PLAY);
        }
        catch
        {
            return false;
        }
    }

    private static nint FindSpotifyMainWindowHandle()
    {
        var processes = GetSpotifyProcesses();
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    nint hwnd = process.MainWindowHandle;
                    if (hwnd != 0)
                    {
                        return hwnd;
                    }
                }
                catch
                {
                    // Ignore exited processes.
                }
            }

            // Fallback for Store/MSIX clients whose MainWindowHandle stays 0.
            nint found = 0;
            try
            {
                var processIds = new HashSet<int>();
                foreach (var process in processes)
                {
                    try
                    {
                        processIds.Add(process.Id);
                    }
                    catch
                    {
                        // Ignore exited processes.
                    }
                }

                if (processIds.Count == 0)
                {
                    return 0;
                }

                EnumWindows((hWnd, _) =>
                {
                    try
                    {
                        if (hWnd == 0 || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        GetWindowThreadProcessId(hWnd, out uint windowPid);
                        if (processIds.Contains((int)windowPid))
                        {
                            found = hWnd;
                            return false;
                        }
                    }
                    catch
                    {
                        // Keep enumerating.
                    }

                    return true;
                }, IntPtr.Zero);
            }
            catch
            {
                // Best effort.
            }

            return found;
        }
        finally
        {
            foreach (var process in processes)
            {
                try { process.Dispose(); } catch { }
            }
        }
    }

    private const int WM_APPCOMMAND = 0x0319;
    private const int SW_SHOWMINNOACTIVE = 7;

    private static bool SendAppCommand(nint hwnd, int appCommand)
    {
        if (hwnd == 0)
        {
            return false;
        }

        try
        {
            nint lParam = (nint)((long)appCommand << 16);
            SendMessage(hwnd, WM_APPCOMMAND, IntPtr.Zero, lParam);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc enumFunc, nint lParam);
}
