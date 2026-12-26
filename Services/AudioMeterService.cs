using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using SpotifyDynamicIsland.Services.Audio;
using SpotifyDynamicIsland.Services.Interop;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Thread-safe, shared Windows Core Audio peak meter + spectrum analyser for the
/// dynamic-island equalizers. Exposes a single <see cref="AudioFrame"/> per poll
/// (RMS level + Bass/Mid/High bands + BeatPunch) captured from the currently
/// targeted media app.
///
/// Capture tiers (best first):
///  Tier 1 — Process Loopback capture (Win10 21H1+ / Win11): raw PCM of the
///           target app's root process tree, FFT-analysed into frequency bands.
///  Tier 2 — Per-session IAudioMeterInformation.GetPeakValue() when loopback is
///           unavailable (isolated to the target app's session).
/// When no matching target session is found, outputs silence instead of falling
/// back to the global system mixer so other apps' audio never leaks into the wave.
///
/// COM interop ([ComImport] interfaces, structs, GUIDs, P/Invoke) lives in
/// <see cref="Services.Interop.AudioCom"/>. Pure Radix-2 FFT + band math lives in
/// <see cref="Services.Audio.FftProcessor"/>.
/// </summary>
public sealed class AudioMeterService : IDisposable
{
    public static AudioMeterService Shared { get; } = new();

    // 48000 Hz stereo IEEE-float loopback configuration.
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int FftSize = 1024;

    // Audio capture stays hot only while actively polled.
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan NoSessionRetryInterval = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan LoopbackFailureCooldown = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LoopbackSilentRevalidateAfter = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan LoopbackRevalidateInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Tier2UpgradeInterval = TimeSpan.FromMilliseconds(2500);

    private readonly object _gate = new();
    private readonly Thread _captureThread;
    private readonly ManualResetEventSlim _wake = new(false);
    private AudioFrame _latestFrame;

    private string? _targetAppId;
    private string? _resolvedTargetAppId; // target currently bound to _loopbackClient / _sessionMeter (capture thread)
    private long _lastPollUtcTicks;
    private bool _threadRunning = true;
    private bool _disposed;

    private int _activeTier; // 0 (none/silent), 1 (loopback) or 2 (session meter)
    private long _lastResolveUtcTicks; // throttle session re-resolution
    private long _lastRevalidateUtcTicks; // throttle silent loopback / Tier 2 upgrade checks

    // Tier 1 loopback state (owned by the capture thread).
    private AudioCom.IAudioClientLoopback? _loopbackClient;
    private AudioCom.IAudioCaptureClient? _captureClient;
    private int _loopbackPid; // PID actually bound to process loopback (usually root)
    private int _loopbackSessionPid; // session PID that triggered the current loopback
    private int _loopbackFailedPid;
    private long _loopbackFailedUntilUtcTicks;
    private long _loopbackLastNonSilentUtcTicks;

    // Tier 2 per-session meter handles.
    private AudioCom.IAudioSessionControl2? _sessionControl;
    private AudioCom.IAudioMeterInformation? _sessionMeter;

    // Audio analysis state.
    private readonly double[] _fftReal = new double[FftSize];
    private readonly double[] _fftImag = new double[FftSize];
    private readonly double[] _window = new double[FftSize];
    private float _rollAvgBass;
    private float _envBass = 0.008f;
    private float _envMid = 0.004f;
    private float _envHigh = 0.001f;

    // Simple idle fast-slew smoothing so the equalizers stay calm between polls.
    private float _smoothLevel;
    private float _smoothBass;
    private float _smoothMid;
    private float _smoothHigh;
    private float _smoothBeat;

    private AudioMeterService()
    {
        // Precompute the Hann window.
        for (int i = 0; i < FftSize; i++)
        {
            _window[i] = 0.5 * (1.0 - Math.Cos((2.0 * Math.PI * i) / (FftSize - 1)));
        }

        _captureThread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "AudioMeterCapture",
            Priority = ThreadPriority.AboveNormal,
        };
        _captureThread.Start();
    }

    /// <summary>
    /// Frequency-separated snapshot of the target app's audio.
    /// </summary>
    public readonly record struct AudioFrame(
        float Level, float Bass, float Mid, float High, float BeatPunch, bool IsProcessLoopback);

    /// <summary>Sets the SMTC SourceAppId whose audio should drive the equalizers.</summary>
    public void SetTargetApp(string? sourceAppId)
    {
        string? normalized = string.IsNullOrWhiteSpace(sourceAppId) ? null : sourceAppId.Trim();
        lock (_gate)
        {
            if (string.Equals(_targetAppId, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _targetAppId = normalized;
            _loopbackFailedPid = 0;
            _loopbackFailedUntilUtcTicks = 0;
            _loopbackPid = 0;
            _loopbackSessionPid = 0;
            _lastResolveUtcTicks = 0;
            _lastRevalidateUtcTicks = 0;
        }
        WakeCapture();
    }

    /// <summary>Returns the latest captured audio frame (fallback tier if none available).</summary>
    public AudioFrame GetAudioFrame()
    {
        AudioFrame latest;
        lock (_gate)
        {
            _lastPollUtcTicks = DateTime.UtcNow.Ticks;
            latest = _latestFrame;
        }
        WakeCapture();
        return latest;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _threadRunning = false;
        _wake.Set();
        try { _captureThread.Join(1500); } catch { }
        TeardownLoopback();
        ReleaseSessionMeter();
        _wake.Dispose();
    }

    // =====================================================================
    //  Capture loop (runs on its own background thread)
    // =====================================================================

    private void CaptureLoop()
    {
        while (_threadRunning)
        {
            bool shouldCapture;
            string? target;
            lock (_gate)
            {
                shouldCapture = _disposed == false;
                target = _targetAppId;
            }

            // Idle/silent: nobody polling us -> stop capture.
            if (!shouldCapture || HasGoneIdle())
            {
                StopCaptureWhileIdle();
                _wake.Reset();
                _wake.Wait(100);
                continue;
            }

            // Consume any pending wake so the per-iteration waits actually throttle.
            _wake.Reset();

            // Re-verify the target session periodically, or immediately after a change.
            EnsureTargetSession(target);

            if (_activeTier == 1)
            {
                CaptureOneLoopbackFrame();
            }
            else
            {
                CaptureMeterFrame();
            }
        }
    }

    private bool HasGoneIdle()
    {
        lock (_gate)
        {
            return DateTime.UtcNow.Ticks - _lastPollUtcTicks > IdleTimeout.Ticks;
        }
    }

    private void StopCaptureWhileIdle()
    {
        if (_activeTier == 1)
        {
            TeardownLoopback();
        }
        else
        {
            ReleaseSessionMeter();
        }
        _activeTier = 0;
        _loopbackPid = 0;
        _loopbackSessionPid = 0;
        _resolvedTargetAppId = null;
        ResetAnalysisState();
    }

    private void WakeCapture()
    {
        _wake.Set();
    }

    // =====================================================================
    //  Target session resolution (all active render endpoints, Tier 1 / 2)
    // =====================================================================

    private void EnsureTargetSession(string? target)
    {
        long now = DateTime.UtcNow.Ticks;

        // Target app changed since the current capture handle was opened -> tear down
        // immediately so the visualizer switches to the newly displayed app's audio.
        if (!string.Equals(_resolvedTargetAppId, target, StringComparison.OrdinalIgnoreCase))
        {
            TeardownLoopback();
            ReleaseSessionMeter();
            lock (_gate)
            {
                _activeTier = 0;
                _loopbackPid = 0;
                _loopbackSessionPid = 0;
                _loopbackFailedPid = 0;
                _loopbackFailedUntilUtcTicks = 0;
                _loopbackLastNonSilentUtcTicks = now;
                _lastResolveUtcTicks = 0;
                _lastRevalidateUtcTicks = 0;
                _resolvedTargetAppId = target;
            }
            ResetAnalysisState();
        }

        if (string.IsNullOrEmpty(target))
        {
            return;
        }

        // If process loopback is already running, keep it unless the PID exited or stayed
        // continuously silent long enough to check for a newer/more active matching session.
        if (_activeTier == 1)
        {
            bool alive = _loopbackPid > 0 && IsProcessAlive(_loopbackPid);
            if (!alive)
            {
                TeardownLoopback();
                ResetAnalysisState();
                lock (_gate)
                {
                    _loopbackPid = 0;
                    _loopbackSessionPid = 0;
                    _loopbackFailedPid = 0;
                    _loopbackFailedUntilUtcTicks = 0;
                    _lastResolveUtcTicks = 0;
                }
            }
            else
            {
                long lastAudio;
                long lastReval;
                lock (_gate)
                {
                    lastAudio = _loopbackLastNonSilentUtcTicks;
                    lastReval = _lastRevalidateUtcTicks;
                }

                if (now - lastAudio < LoopbackSilentRevalidateAfter.Ticks ||
                    now - lastReval < LoopbackRevalidateInterval.Ticks)
                {
                    return;
                }

                lock (_gate)
                {
                    _lastRevalidateUtcTicks = now;
                }

                // Only rebind if a different active matching session appeared so a genuinely
                // quiet/paused track does not churn loopback handles.
                int candidatePid = -1;
                AudioCom.IAudioSessionControl2? candidateControl = null;
                AudioCom.IAudioMeterInformation? candidateMeter = null;
                TryFindTargetSession(target, ref candidatePid, ref candidateControl, ref candidateMeter);

                if (candidateControl is null || candidateMeter is null || candidatePid <= 0)
                {
                    if (candidateControl is not null)
                    {
                        try { Marshal.ReleaseComObject(candidateControl); } catch { }
                    }
                    return;
                }

                int candidateRoot = ResolveRootProcessId(candidatePid);
                if (candidatePid == _loopbackSessionPid || candidateRoot == _loopbackPid)
                {
                    try { Marshal.ReleaseComObject(candidateControl); } catch { }
                    return;
                }

                if (TryStartLoopbackForSession(candidatePid, candidateRoot, out AudioCom.IAudioClientLoopback? newClient, out AudioCom.IAudioCaptureClient? newCapture, out int newBoundPid))
                {
                    try { Marshal.ReleaseComObject(candidateControl); } catch { }
                    TeardownLoopback();
                    ResetAnalysisState();
                    lock (_gate)
                    {
                        _activeTier = 1;
                        _loopbackPid = newBoundPid;
                        _loopbackSessionPid = candidatePid;
                        _loopbackClient = newClient;
                        _captureClient = newCapture;
                        _loopbackLastNonSilentUtcTicks = now;
                    }
                    return;
                }

                try { Marshal.ReleaseComObject(candidateControl); } catch { }
                return;
            }
        }

        if (_activeTier == 2 && _sessionMeter is not null && SessionStillValid(target))
        {
            // Periodically retry upgrading from Tier 2 to Tier 1 once any loopback cooldown expires.
            long lastUpgrade;
            lock (_gate)
            {
                lastUpgrade = _lastRevalidateUtcTicks;
            }

            if (now - lastUpgrade < Tier2UpgradeInterval.Ticks)
            {
                return;
            }

            lock (_gate)
            {
                _lastRevalidateUtcTicks = now;
            }
        }
        else if (_activeTier == 0)
        {
            // Retry quickly while waiting for a freshly started app to register its WASAPI session.
            lock (_gate)
            {
                if (now - _lastResolveUtcTicks < NoSessionRetryInterval.Ticks)
                {
                    return;
                }
                _lastResolveUtcTicks = now;
            }
        }

        // Resolve the best matching session across all active render endpoints.
        int pid = -1;
        AudioCom.IAudioSessionControl2? control = null;
        AudioCom.IAudioMeterInformation? meter = null;
        TryFindTargetSession(target, ref pid, ref control, ref meter);

        if (control is not null && meter is not null && pid > 0)
        {
            int rootPid = ResolveRootProcessId(pid);
            if (TryStartLoopbackForSession(pid, rootPid, out AudioCom.IAudioClientLoopback? client, out AudioCom.IAudioCaptureClient? capture, out int boundPid))
            {
                try { Marshal.ReleaseComObject(control); } catch { }
                ReleaseSessionMeter();
                lock (_gate)
                {
                    _activeTier = 1;
                    _loopbackPid = boundPid;
                    _loopbackSessionPid = pid;
                    _loopbackClient = client;
                    _captureClient = capture;
                    _loopbackLastNonSilentUtcTicks = now;
                    _lastRevalidateUtcTicks = now;
                }
                return;
            }

            Log.Warn("Loopback capture unavailable; falling back to per-session meter");
            ReleaseSessionMeter();
            lock (_gate)
            {
                _activeTier = 2;
                _sessionControl = control;
                _sessionMeter = meter;
                _lastRevalidateUtcTicks = now;
            }
            return;
        }

        if (control is not null)
        {
            try { Marshal.ReleaseComObject(control); } catch { }
        }

        // No matching session on any active render device -> stay silent (never leak global mixer audio).
        ReleaseSessionMeter();
        lock (_gate)
        {
            _activeTier = 0;
        }
        ResetAnalysisState();
    }

    private bool TryStartLoopbackForSession(
        int sessionPid,
        int rootPid,
        out AudioCom.IAudioClientLoopback? client,
        out AudioCom.IAudioCaptureClient? capture,
        out int boundPid)
    {
        if (TryStartLoopback(rootPid, out client, out capture))
        {
            boundPid = rootPid;
            return true;
        }

        if (rootPid != sessionPid && TryStartLoopback(sessionPid, out client, out capture))
        {
            boundPid = sessionPid;
            return true;
        }

        client = null;
        capture = null;
        boundPid = 0;
        return false;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Walks up parent processes with the same executable name so process loopback captures
    /// the target application's entire process tree (e.g., main chrome.exe / Spotify.exe)
    /// rather than a single transient audio subprocess.
    /// </summary>
    private static int ResolveRootProcessId(int pid)
    {
        if (pid <= 0)
        {
            return pid;
        }

        nint snapshot = AudioCom.CreateToolhelp32Snapshot(AudioCom.TH32CS_SNAPPROCESS, 0);
        if (snapshot == AudioCom.INVALID_HANDLE_VALUE)
        {
            return pid;
        }

        try
        {
            var map = new Dictionary<int, (int ParentPid, string ExeName)>();
            var entry = new AudioCom.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<AudioCom.PROCESSENTRY32W>() };

            if (AudioCom.Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    int entryPid = (int)entry.th32ProcessID;
                    int parentPid = (int)entry.th32ParentProcessID;
                    string exe = entry.szExeFile ?? string.Empty;
                    map[entryPid] = (parentPid, exe);
                }
                while (AudioCom.Process32NextW(snapshot, ref entry));
            }

            if (!map.TryGetValue(pid, out var current) || string.IsNullOrEmpty(current.ExeName))
            {
                return pid;
            }

            string targetExe = current.ExeName;
            int rootPid = pid;
            var visited = new HashSet<int> { pid };

            while (current.ParentPid > 0 &&
                   visited.Add(current.ParentPid) &&
                   map.TryGetValue(current.ParentPid, out var parent) &&
                   string.Equals(parent.ExeName, targetExe, StringComparison.OrdinalIgnoreCase))
            {
                rootPid = current.ParentPid;
                current = parent;
            }

            return rootPid;
        }
        catch
        {
            return pid;
        }
        finally
        {
            AudioCom.CloseHandle(snapshot);
        }
    }

    private bool SessionStillValid(string? target)
    {
        if (_sessionControl is null)
        {
            return false;
        }
        try
        {
            int hr = _sessionControl.GetProcessId(out int pid);
            if (hr != 0 || pid <= 0)
            {
                return false;
            }
            string sessionId = GetSessionIdentifier(_sessionControl);
            return MatchesTarget(target, pid, sessionId);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Enumerates sessions across ALL active render endpoints and picks the one whose
    /// session id / process name best matches the SMTC SourceAppId (preferring active
    /// sessions and highest peak so per-app device routing never drops the match).
    /// </summary>
    private void TryFindTargetSession(
        string? target,
        ref int outPid,
        ref AudioCom.IAudioSessionControl2? outControl,
        ref AudioCom.IAudioMeterInformation? outMeter)
    {
        AudioCom.IMMDeviceEnumerator? enumerator = null;
        AudioCom.IMMDeviceCollection? devices = null;

        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        AudioCom.IAudioSessionControl2? bestControl = null;
        AudioCom.IAudioMeterInformation? bestMeter = null;
        int bestPid = -1;
        float bestPeak = -1f;
        int bestState = -1;

        try
        {
            enumerator = Activator.CreateInstance(Type.GetTypeFromCLSID(AudioCom.CLSID_MMDeviceEnumerator)!) as AudioCom.IMMDeviceEnumerator;
            if (enumerator is null)
            {
                return;
            }

            int hr = enumerator.EnumAudioEndpoints(0 /* eRender */, AudioCom.DEVICE_STATE_ACTIVE, out devices);
            if (hr != 0 || devices is null)
            {
                return;
            }

            if (devices.GetCount(out uint deviceCount) != 0 || deviceCount == 0)
            {
                return;
            }

            Guid sessionMgrIid = AudioCom.IID_IAudioSessionManager2;

            for (uint d = 0; d < deviceCount; d++)
            {
                AudioCom.IMMDevice? device = null;
                AudioCom.IAudioSessionManager2? manager = null;
                AudioCom.IAudioSessionEnumerator? sessions = null;
                try
                {
                    if (devices.Item(d, out device) != 0 || device is null)
                    {
                        continue;
                    }

                    hr = device.Activate(ref sessionMgrIid, (int)AudioCom.CLSCTX_ALL, IntPtr.Zero, out object? mgrObj);
                    if (hr != 0 || mgrObj is not AudioCom.IAudioSessionManager2 mgr)
                    {
                        continue;
                    }
                    manager = mgr;

                    hr = manager.GetSessionEnumerator(out sessions);
                    if (hr != 0 || sessions is null)
                    {
                        continue;
                    }

                    if (sessions.GetCount(out int count) != 0)
                    {
                        continue;
                    }

                    for (int i = 0; i < count; i++)
                    {
                        if (sessions.GetSession(i, out AudioCom.IAudioSessionControl? controlObj) != 0 || controlObj is null)
                        {
                            if (controlObj is not null)
                            {
                                try { Marshal.ReleaseComObject(controlObj); } catch { }
                            }
                            continue;
                        }

                        bool keep = false;
                        try
                        {
                            if (controlObj is not AudioCom.IAudioSessionControl2 c2)
                            {
                                continue;
                            }

                            string sessionId = GetSessionIdentifier(c2);
                            int pid;
                            try { c2.GetProcessId(out pid); }
                            catch { continue; }
                            if (pid <= 0)
                            {
                                continue;
                            }

                            if (!MatchesTarget(target, pid, sessionId))
                            {
                                continue;
                            }

                            int state = 0;
                            try { c2.GetState(out state); } catch { }

                            AudioCom.IAudioMeterInformation? m = GetSessionMeter(c2);
                            float peak = -1f;
                            if (m is not null)
                            {
                                try { if (m.GetPeakValue(out peak) != 0) peak = -1f; } catch { peak = -1f; }
                            }

                            bool better = bestControl is null ||
                                         (state == 1 && bestState != 1) ||   // prefer active
                                         (state == bestState && peak > bestPeak);
                            if (better)
                            {
                                if (bestControl is not null)
                                {
                                    try { Marshal.ReleaseComObject(bestControl); } catch { }
                                }
                                bestControl = c2;
                                bestMeter = m;
                                bestPid = pid;
                                bestPeak = peak;
                                bestState = state;
                                keep = true;
                            }
                        }
                        finally
                        {
                            if (!keep)
                            {
                                try { Marshal.ReleaseComObject(controlObj); } catch { }
                            }
                        }
                    }
                }
                catch
                {
                    // Skip broken/hot-unplugged endpoints and keep checking the others.
                }
                finally
                {
                    if (sessions is not null)
                    {
                        try { Marshal.ReleaseComObject(sessions); } catch { }
                    }
                    if (manager is not null)
                    {
                        try { Marshal.ReleaseComObject(manager); } catch { }
                    }
                    if (device is not null)
                    {
                        try { Marshal.ReleaseComObject(device); } catch { }
                    }
                }
            }

            if (bestControl is not null && bestMeter is not null)
            {
                outControl = bestControl;
                outMeter = bestMeter;
                outPid = bestPid;
                bestControl = null;
                bestMeter = null;
            }
        }
        catch
        {
            // Fall through.
        }
        finally
        {
            if (bestControl is not null)
            {
                try { Marshal.ReleaseComObject(bestControl); } catch { }
            }
            if (devices is not null)
            {
                try { Marshal.ReleaseComObject(devices); } catch { }
            }
            if (enumerator is not null)
            {
                try { Marshal.ReleaseComObject(enumerator); } catch { }
            }
        }
    }

    private static string GetSessionIdentifier(AudioCom.IAudioSessionControl2 c2)
    {
        try
        {
            c2.GetSessionIdentifier(out string id);
            return id ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static AudioCom.IAudioMeterInformation? GetSessionMeter(object c)
    {
        try
        {
            return c as AudioCom.IAudioMeterInformation;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Matches a normalized SMTC SourceAppId against a session's process id + session identifier.
    /// </summary>
    private static bool MatchesTarget(string? target, int pid, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        string t = target.Trim();
        string sessionIdLower = sessionId?.ToLowerInvariant() ?? string.Empty;
        string tLower = t.ToLowerInvariant();
        string procName = GetProcessNameLower(pid);

        // 1) Direct AUMID / identifier containment.
        if (sessionIdLower.Length > 0 && (sessionIdLower.Contains(tLower, StringComparison.Ordinal) || tLower.Contains(sessionIdLower, StringComparison.Ordinal)))
        {
            return true;
        }

        // 2) Process-name token matching against a known set of names.
        if (procName.Length > 0 && tLower.Contains(procName, StringComparison.Ordinal))
        {
            return true;
        }

        // 3) Browser AUMID prefixes (Chrome._crx_..., MSEdge._crx_...) and known app tokens.
        foreach (string token in KnownTargetTokens(tLower))
        {
            // Guard against silent background WebView2 hosts hijacking regular Edge sessions.
            if (string.Equals(token, "msedge", StringComparison.Ordinal) &&
                (procName.Contains("webview2", StringComparison.Ordinal) ||
                 sessionIdLower.Contains("webview2", StringComparison.Ordinal)))
            {
                continue;
            }

            if (procName.Length > 0 && procName.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
            if (sessionIdLower.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> KnownTargetTokens(string targetLower)
    {
        if (targetLower.Contains("spotify") || targetLower.Contains("account_prod@microsoft.com"))
            return new[] { "spotify" };
        if (targetLower.Contains("chrome")) return new[] { "chrome" };
        if (targetLower.Contains("msedgewebview2") || targetLower.Contains("webview2"))
            return new[] { "msedgewebview2" };
        if (targetLower.Contains("msedge") || targetLower.Contains("edge")) return new[] { "msedge" };
        if (targetLower.Contains("firefox")) return new[] { "firefox" };
        if (targetLower.Contains("brave")) return new[] { "brave" };
        if (targetLower.Contains("opera")) return new[] { "opera", "opera_gx" };
        if (targetLower.Contains("vivaldi")) return new[] { "vivaldi" };
        if (targetLower.Contains("vlc")) return new[] { "vlc" };
        if (targetLower.Contains("foobar")) return new[] { "foobar2000", "foobar" };
        if (targetLower.Contains("musicbee")) return new[] { "musicbee" };
        if (targetLower.Contains("applemusic") || targetLower.Contains("itunes")) return new[] { "applemusic", "music", "itunes" };
        if (targetLower.Contains("zunemusic") || targetLower.Contains("media player")) return new[] { "music", "wmplayer" };
        // Generic: fall back to the last path segment of the AUMID if it looks like an exe name.
        return new[] { targetLower };
    }

    private static string GetProcessNameLower(int pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            string name = proc?.ProcessName ?? string.Empty;
            return name.ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    private void CaptureMeterFrame()
    {
        AudioCom.IAudioMeterInformation? meter = null;
        int tier;
        lock (_gate)
        {
            tier = _activeTier;
            meter = tier == 2 ? _sessionMeter : null;
        }

        if (tier != 2 || meter is null)
        {
            PushFrame(default);
            _wake.Wait(50);
            return;
        }

        float peak = 0f;
        try { if (meter.GetPeakValue(out peak) != 0) peak = 0f; } catch { peak = 0f; }

        float level = Math.Clamp(peak, 0f, 1f);
        // Tier 2 has no spectrum; drive all bands from the isolated session peak.
        PushFrame(new AudioFrame(level, level, level, level, level, false));

        _wake.Wait(15);
    }

    // =====================================================================
    //  Tier 1: Process loopback capture
    // =====================================================================

    private bool TryStartLoopback(int pid, out AudioCom.IAudioClientLoopback? client, out AudioCom.IAudioCaptureClient? capture)
    {
        client = null;
        capture = null;

        long now = DateTime.UtcNow.Ticks;
        lock (_gate)
        {
            if (_loopbackFailedPid == pid && now < _loopbackFailedUntilUtcTicks)
            {
                return false;
            }
        }

        try
        {
            // Activate the process-loopback IAudioClient on the virtual loopback device.
            var propVar = BuildProcessLoopbackActivationParams(pid);
            var completion = new AudioCom.ActivateCompletionHandler(propVar.blob.pBlobData);

            Guid audioClientIid = AudioCom.IID_IAudioClient;
            int hr = AudioCom.ActivateAudioInterfaceAsync(
                AudioCom.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                ref audioClientIid,
                ref propVar,
                completion,
                out _);
            if (hr != 0)
            {
                completion.FreeActivationParams();
                MarkLoopbackFailed(pid);
                return false;
            }

            // Wait for the async activation to finish and read the activated IAudioClient.
            AudioCom.IAudioClientLoopback? activated = null;
            if (!completion.Done.Wait(4000) || (activated = completion.Result) is null)
            {
                MarkLoopbackFailed(pid);
                return false;
            }

            if (!TryInitializeLoopbackClient(activated, out AudioCom.IAudioCaptureClient? cap))
            {
                try { Marshal.ReleaseComObject(activated); } catch { }
                MarkLoopbackFailed(pid);
                return false;
            }

            client = activated;
            capture = cap;
            return true;
        }
        catch
        {
            Log.Warn($"Process loopback activation failed for PID {pid}");
            MarkLoopbackFailed(pid);
            return false;
        }
    }

    private bool TryInitializeLoopbackClient(AudioCom.IAudioClientLoopback client, out AudioCom.IAudioCaptureClient? capture)
    {
        capture = null;
        try
        {
            // Shared-mode loopback with auto-conversion to our requested IEEE-float format.
            uint flags = AudioCom.AUDCLNT_STREAMFLAGS_LOOPBACK | AudioCom.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AudioCom.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            AudioCom.WAVEFORMATEX fmt = CreateWaveFormatEx(SampleRate, Channels);
            int hr = client.Initialize(
                AudioCom.AudioClientShareMode.Shared,
                flags,
                TimeSpanToHns(TimeSpan.FromMilliseconds(100)),
                0,
                ref fmt,
                IntPtr.Zero);
            if (hr != 0)
            {
                return false;
            }

            Guid captureIid = typeof(AudioCom.IAudioCaptureClient).GUID;
            hr = client.GetService(ref captureIid, out object? svc);
            if (hr != 0 || svc is not AudioCom.IAudioCaptureClient cap)
            {
                return false;
            }

            hr = client.Start();
            if (hr != 0)
            {
                return false;
            }

            capture = cap;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void CaptureOneLoopbackFrame()
    {
        AudioCom.IAudioClientLoopback? client;
        AudioCom.IAudioCaptureClient? capture;
        lock (_gate)
        {
            client = _loopbackClient;
            capture = _captureClient;
        }
        if (client is null || capture is null)
        {
            _wake.Wait(15);
            return;
        }

        // Loopback capture is fire-and-forget; if we've stopped polling, idle logic tears it down.
        uint packetLength = 0;
        int hr = capture.GetNextPacketSize(out packetLength);
        if (hr == AudioCom.AUDCLNT_E_DEVICE_INVALIDATED)
        {
            // Device changed: tear down and allow a fresh loopback attempt next iteration.
            lock (_gate)
            {
                TeardownLoopback();
                _loopbackFailedPid = 0;
                _loopbackFailedUntilUtcTicks = 0;
            }
            _wake.Wait(20);
            return;
        }
        if (hr != 0 || packetLength == 0)
        {
            _wake.Wait(10);
            return;
        }

        bool gotData = false;

        while (packetLength > 0)
        {
            IntPtr dataPtr;
            uint numFrames;
            uint bufferFlags;
            hr = capture.GetBuffer(out dataPtr, out numFrames, out bufferFlags, out _, out _);
            if (hr == AudioCom.AUDCLNT_E_DEVICE_INVALIDATED)
            {
                lock (_gate)
                {
                    TeardownLoopback();
                    _loopbackFailedPid = 0;
                    _loopbackFailedUntilUtcTicks = 0;
                }
                _wake.Wait(20);
                return;
            }
            if (hr != 0 || numFrames == 0)
            {
                break;
            }

            if ((bufferFlags & AudioCom.AUDCLNT_BUFFERFLAGS_SILENT) == 0 && dataPtr != IntPtr.Zero)
            {
                float[]? frame = DownmixToMono(dataPtr, numFrames);
                if (frame is not null)
                {
                    gotData = true;
                    AnalyzeFrame(frame);
                }
            }
            else
            {
                // SILENT buffer -> contribute zeros.
                AnalyzeFrame(new float[numFrames]);
                gotData = true;
            }

            capture.ReleaseBuffer(numFrames);
            hr = capture.GetNextPacketSize(out packetLength);
            if (hr != 0)
            {
                break;
            }
        }

        if (gotData)
        {
            if (_smoothLevel > 0.002f)
            {
                lock (_gate)
                {
                    _loopbackLastNonSilentUtcTicks = DateTime.UtcNow.Ticks;
                }
            }

            // Compute BeatPunch from bass flux relative to the rolling average.
            float beat = ComputeBeatPunch();
            PushFrame(new AudioFrame(_smoothLevel, _smoothBass, _smoothMid, _smoothHigh, beat, true));
        }
        else
        {
            PushFrame(new AudioFrame(_smoothLevel, _smoothBass, _smoothMid, _smoothHigh, _smoothBeat, true));
        }

        _wake.Wait(5);
    }

    private float[]? DownmixToMono(IntPtr dataPtr, uint numFrames)
    {
        int frameCount = (int)numFrames;
        int count = frameCount * Channels;
        if (count <= 0)
        {
            return null;
        }

        var samples = new float[count];
        Marshal.Copy(dataPtr, samples, 0, count);

        var mono = new float[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            mono[i] = (samples[i * 2] + samples[i * 2 + 1]) * 0.5f;
        }
        return mono;
    }

    /// <summary>
    /// Windows a chunk of mono samples, runs an in-place Radix-2 FFT and bins the
    /// resulting magnitudes into Bass / Mid / High energy + an overall RMS level.
    /// </summary>
    private void AnalyzeFrame(float[] mono)
    {
        int n = FftSize;
        // Clear the analysis buffer.
        Array.Clear(_fftReal, 0, n);
        Array.Clear(_fftImag, 0, n);

        int write = Math.Min(n, mono.Length);
        for (int i = 0; i < write; i++)
        {
            _fftReal[i] = mono[i] * _window[i];
        }

        // In-place Cooley-Tukey (radix-2). n is a power of two (1024).
        FftProcessor.Transform(_fftReal, _fftImag, n);

        FftProcessor.BandEnergies(_fftReal, _fftImag, SampleRate, n,
            out double bassMean, out double midMean, out double highMean);

        float bassVal = FftProcessor.NormalizeBand((float)bassMean, ref _envBass, 0.002f);
        float midVal = FftProcessor.NormalizeBand((float)midMean, ref _envMid, 0.001f);
        float highVal = FftProcessor.NormalizeBand((float)highMean, ref _envHigh, 0.0003f);

        // RMS level across the mono block.
        float rms = FftProcessor.ComputeRms(mono);
        float level = Math.Clamp(rms * 5.0f, 0f, 1f);

        // Fast-slew smoothing for stable animation values.
        _smoothLevel += (level - _smoothLevel) * 0.45f;
        _smoothBass += (bassVal - _smoothBass) * 0.55f;
        _smoothMid += (midVal - _smoothMid) * 0.45f;
        _smoothHigh += (highVal - _smoothHigh) * 0.45f;
    }

    private float ComputeBeatPunch()
    {
        // Fast bass flux onset: how much the current bass exceeds the rolling average.
        float avg = _rollAvgBass;
        _rollAvgBass += (_smoothBass - _rollAvgBass) * 0.18f;

        float diff = _smoothBass - (avg * 1.05f);
        float punch = Math.Clamp(diff / 0.22f, 0f, 1f);
        _smoothBeat += (punch - _smoothBeat) * (punch > _smoothBeat ? 0.65f : 0.25f);
        return _smoothBeat;
    }

    private void ResetAnalysisState()
    {
        _smoothLevel = 0f;
        _smoothBass = 0f;
        _smoothMid = 0f;
        _smoothHigh = 0f;
        _smoothBeat = 0f;
        _rollAvgBass = 0f;
        _envBass = 0.008f;
        _envMid = 0.004f;
        _envHigh = 0.001f;
        lock (_gate)
        {
            _latestFrame = default;
        }
    }

    private void PushFrame(AudioFrame frame)
    {
        lock (_gate)
        {
            _latestFrame = frame;
        }
    }

    private void MarkLoopbackFailed(int pid)
    {
        lock (_gate)
        {
            _loopbackFailedPid = pid;
            _loopbackFailedUntilUtcTicks = DateTime.UtcNow.Ticks + LoopbackFailureCooldown.Ticks;
        }
    }

    private void TeardownLoopback()
    {
        lock (_gate)
        {
            try { _loopbackClient?.Stop(); } catch { }
            if (_loopbackClient is not null)
            {
                try { Marshal.ReleaseComObject(_loopbackClient); } catch { }
            }
            if (_captureClient is not null)
            {
                try { Marshal.ReleaseComObject(_captureClient); } catch { }
            }
            _loopbackClient = null;
            _captureClient = null;
            _activeTier = 0;
        }
    }

    private void ReleaseSessionMeter()
    {
        lock (_gate)
        {
            if (_sessionMeter is not null) { try { Marshal.ReleaseComObject(_sessionMeter); } catch { } _sessionMeter = null; }
            if (_sessionControl is not null) { try { Marshal.ReleaseComObject(_sessionControl); } catch { } _sessionControl = null; }
        }
    }

    // =====================================================================
    //  P/Invoke helpers
    // =====================================================================

    private static long TimeSpanToHns(TimeSpan ts) => ts.Ticks;

    private static AudioCom.WAVEFORMATEX CreateWaveFormatEx(int sampleRate, int channels)
    {
        // 32-bit IEEE float PCM.
        int blockAlign = channels * 4;
        int avgBytesPerSec = sampleRate * blockAlign;
        return new AudioCom.WAVEFORMATEX
        {
            wFormatTag = 3, // WAVE_FORMAT_IEEE_FLOAT
            nChannels = (ushort)channels,
            nSamplesPerSec = (uint)sampleRate,
            nAvgBytesPerSec = (uint)avgBytesPerSec,
            nBlockAlign = (ushort)blockAlign,
            wBitsPerSample = 32,
            cbSize = 0,
        };
    }

    // Activation parameters for process loopback.
    private static AudioCom.PROPVARIANT BuildProcessLoopbackActivationParams(int pid)
    {
        int structSize = Marshal.SizeOf<AudioCom.AUDIOCLIENT_ACTIVATION_PARAMS>();
        int blobSize = structSize;
        var hGlobal = Marshal.AllocHGlobal(blobSize);

        var blob = new AudioCom.BLOB { cbSize = (uint)blobSize, pBlobData = hGlobal };
        var p = new AudioCom.PROPVARIANT
        {
            vt = 65, // VT_BLOB
            wReserved1 = 0,
            wReserved2 = 0,
            wReserved3 = 0,
            blob = blob,
        };

        // Write the activation params at pBlobData.
        Marshal.WriteInt32(hGlobal, 0, 1 /* ActivationType = ProcessLoopback */);
        // PROCESS_LOOPBACK_PARAMS: ActivationType(4) + TargetProcessId(4) + ProcessLoopbackMode(4).
        Marshal.WriteInt32(hGlobal, 4, pid);
        Marshal.WriteInt32(hGlobal, 8, 0 /* INCLUDE_TARGET_PROCESS_TREE */);

        return p;
    }
}
