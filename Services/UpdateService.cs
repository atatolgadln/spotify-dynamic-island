using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Lightweight, thread-safe wrapper around <see cref="UpdateManager"/> that checks
/// GitHub Releases for new versions in the background and exposes observable state
/// for the tray menu. Every Velopack call is guarded so update failures can never
/// take the app down.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private const string GitHubRepoUrl = "https://github.com/atatolgadln/spotify-dynamic-island";

    private static readonly TimeSpan InitialPollDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromHours(4);

    private readonly UpdateManager? _updateManager;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _pollingCts;
    private UpdateInfo? _pendingUpdate;
    private UpdateStatus _status = UpdateStatus.Idle;
    private string? _availableVersion;
    private int _downloadProgress;
    private bool _disposed;

    public event Action? StateChanged;

    public bool IsInstalled { get; }

    public string CurrentVersion { get; }

    public UpdateStatus Status
    {
        get { lock (_stateLock) { return _status; } }
    }

    public string? AvailableVersion
    {
        get { lock (_stateLock) { return _availableVersion; } }
    }

    public int DownloadProgress
    {
        get { lock (_stateLock) { return _downloadProgress; } }
    }

    public UpdateService()
    {
        CurrentVersion = FormatAssemblyVersion();

        try
        {
            // GithubSource: repo URL, no access token (public releases), stable releases only.
            // Velopack.UpdateManager is NOT IDisposable in Velopack 1.2.x — no using/Dispose needed.
            var source = new GithubSource(GitHubRepoUrl, accessToken: null, prerelease: false);
            _updateManager = new UpdateManager(source);
            IsInstalled = _updateManager.IsInstalled;

            string? installedVersion = _updateManager.CurrentVersion?.ToString();
            if (!string.IsNullOrWhiteSpace(installedVersion))
            {
                CurrentVersion = installedVersion;
            }
        }
        catch (Exception ex)
        {
            // Never let update infrastructure initialization crash the app (e.g. portable/unpacked runs).
            System.Diagnostics.Debug.WriteLine(ex);
            Log.Warn("Update manager initialization failed");
            _updateManager = null;
            IsInstalled = false;
        }
    }

    private static string FormatAssemblyVersion()
    {
        Version? version = Assembly.GetExecutingAssembly().GetName().Version;
        return version is null
            ? "0.0.0"
            : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    /// <summary>
    /// Starts the background polling loop: waits 5 seconds after startup, checks for a
    /// newer release (downloading it silently), then re-checks every 4 hours.
    /// No-op when the app is not running from a Velopack installation.
    /// </summary>
    public void StartBackgroundPolling()
    {
        if (!IsInstalled || _disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_pollingCts is not null)
            {
                return;
            }

            _pollingCts = new CancellationTokenSource();
        }

        _ = Task.Run(() => PollLoopAsync(_pollingCts.Token));
    }

    private async Task PollLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(InitialPollDelay, cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                await CheckAndDownloadAsync(userInitiated: false).ConfigureAwait(false);
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            Log.Warn("Update background poll failed");
        }
    }

    /// <summary>
    /// Checks GitHub Releases for a newer version and downloads it in the background.
    /// Concurrent calls are coalesced: a second caller is a no-op until the active check finishes.
    /// </summary>
    /// <param name="userInitiated">True when triggered from the tray menu; failures then surface as <see cref="UpdateStatus.Error"/>.</param>
    public async Task CheckAndDownloadAsync(bool userInitiated = false)
    {
        if (_disposed)
        {
            return;
        }

        if (!await _checkGate.WaitAsync(0).ConfigureAwait(false))
        {
            // A check is already in flight.
            return;
        }

        try
        {
            if (!IsInstalled || _updateManager is null)
            {
                if (userInitiated)
                {
                    SetIdleState(UpdateStatus.NotInstalled);
                }

                return;
            }

            if (Status == UpdateStatus.ReadyToRestart)
            {
                // An update is already downloaded and waiting for the user to restart.
                return;
            }

            SetState(UpdateStatus.Checking, availableVersion: null, downloadProgress: 0);

            UpdateInfo? updateInfo = await _updateManager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (updateInfo is null)
            {
                SetIdleState(UpdateStatus.UpToDate);
                return;
            }

            string targetVersion = updateInfo.TargetFullRelease?.Version?.ToString() ?? string.Empty;
            SetState(UpdateStatus.Downloading, targetVersion, downloadProgress: 0);

            // Throttle progress events so the UI is not rebuilt on every percentage point.
            int lastReportedProgress = -1;
            await _updateManager.DownloadUpdatesAsync(updateInfo, progress =>
            {
                int clamped = Math.Clamp(progress, 0, 100);
                if (clamped == lastReportedProgress)
                {
                    return;
                }

                // Report at most every 5%.
                if (clamped != 100 && (clamped - lastReportedProgress) < 5)
                {
                    return;
                }

                lastReportedProgress = clamped;
                lock (_stateLock)
                {
                    _downloadProgress = clamped;
                }

                StateChanged?.Invoke();
            }).ConfigureAwait(false);

            _pendingUpdate = updateInfo;
            SetState(UpdateStatus.ReadyToRestart, targetVersion, downloadProgress: 100);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            Log.Warn("Update check failed");
            SetIdleState(userInitiated ? UpdateStatus.Error : UpdateStatus.Idle);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    /// <summary>
    /// Applies the downloaded update and restarts the application. The optional
    /// <paramref name="beforeRestart"/> hook lets the caller release the single-instance
    /// mutex and dispose tray resources before Velopack relaunches the process.
    /// </summary>
    /// <returns>True if the restart was initiated; false if no update is ready.</returns>
    public bool ApplyUpdateAndRestart(Action? beforeRestart = null)
    {
        UpdateInfo? pendingUpdate = _pendingUpdate;
        if (_updateManager is null || pendingUpdate is null)
        {
            return false;
        }

        beforeRestart?.Invoke();
        _updateManager.ApplyUpdatesAndRestart(pendingUpdate);
        return true;
    }

    private void SetState(UpdateStatus status, string? availableVersion, int downloadProgress)
    {
        lock (_stateLock)
        {
            _status = status;
            _availableVersion = availableVersion;
            _downloadProgress = downloadProgress;
        }

        StateChanged?.Invoke();
    }

    private void SetIdleState(UpdateStatus status) => SetState(status, availableVersion: null, downloadProgress: 0);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _pollingCts;
            _pollingCts = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }

            cts.Dispose();
        }

        _checkGate.Dispose();
    }
}

public enum UpdateStatus
{
    Idle,
    Checking,
    Downloading,
    ReadyToRestart,
    UpToDate,
    NotInstalled,
    Error,
}
