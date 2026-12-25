using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Thread-safe, shared Windows Core Audio peak meter + spectrum analyser for the
/// dynamic-island equalizers. Exposes a single <see cref="AudioFrame"/> per poll
/// (RMS level + Bass/Mid/High bands + BeatPunch) captured from the currently
/// targeted media app.
///
/// Capture tiers (best first):
///  Tier 1 — Process Loopback capture (Win10 21H1+ / Win11): raw PCM of the
///           target app's audio tree, FFT-analysed into frequency bands.
///  Tier 2 — Per-session IAudioMeterInformation.GetPeakValue() when loopback is
///           unavailable (isolated to the target app's session).
///  Tier 3 — Global default-render-endpoint peak meter (fallback).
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

    // COM GUIDs / constants
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    private static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    private const uint CLSCTX_ALL = 0x17;

    // AUDCLNT stream flags
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

    // AUDCLNT buffer flags
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);

    private readonly object _gate = new();
    private readonly Thread _captureThread;
    private readonly ManualResetEventSlim _wake = new(false);
    private AudioFrame _latestFrame;

    private string? _targetAppId;
    private string? _resolvedTargetAppId; // target currently bound to _loopbackClient / _sessionMeter (capture thread)
    private long _lastPollUtcTicks;
    private bool _threadRunning = true;
    private bool _disposed;

    private int _activeTier; // 1, 2 or 3
    private long _lastResolveUtcTicks; // throttle session re-resolution (~1.5s)

    // Tier 1 loopback state (owned by the capture thread).
    private IAudioClientLoopback? _loopbackClient;
    private IAudioCaptureClient? _captureClient;
    private int _loopbackPid;
    private int _loopbackFailed; // set once a loopback init error is observed for current pid

    // Tier 2/3 per-session meter handles.
    private IAudioSessionControl2? _sessionControl;
    private IAudioMeterInformation? _sessionMeter;
    private IMMDevice? _endpointDevice;
    private IAudioMeterInformation? _endpointMeter;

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
            _loopbackFailed = 0;
            _loopbackPid = 0;
            _lastResolveUtcTicks = 0;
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
        ReleaseEndpointMeter();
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
            ReleaseEndpointMeter();
        }
        _activeTier = 0;
        _loopbackPid = 0;
        _resolvedTargetAppId = null;
    }

    private void WakeCapture()
    {
        _wake.Set();
    }

    // =====================================================================
    //  Target session resolution (Tier 2 / Tier 3 meter handles)
    // =====================================================================

    private void EnsureTargetSession(string? target)
    {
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
                _loopbackFailed = 0;
                _lastResolveUtcTicks = 0;
                _resolvedTargetAppId = target;
            }
            ResetAnalysisState();
        }

        // If process loopback is already running for this target, keep it.
        if (_activeTier == 1 && !string.IsNullOrEmpty(target))
        {
            return;
        }

        if (_activeTier == 2 && _sessionMeter is not null && SessionStillValid(target))
        {
            return;
        }

        // Throttle full re-resolution to ~1.5s so we don't enumerate the session
        // table on every 15ms poll while in fallback tiers.
        lock (_gate)
        {
            long now = DateTime.UtcNow.Ticks;
            if (_activeTier == 2 || _activeTier == 3)
            {
                if (now - _lastResolveUtcTicks < IdleTimeout.Ticks)
                {
                    return;
                }
                _lastResolveUtcTicks = now;
            }
        }

        // Resolve the best matching session.
        int pid = -1;
        IAudioSessionControl2? control = null;
        IAudioMeterInformation? meter = null;
        TryFindTargetSession(target, ref pid, ref control, ref meter);

        if (control is not null && meter is not null && pid > 0 && TryStartLoopback(pid, out IAudioClientLoopback? client, out IAudioCaptureClient? capture))
        {
            try { Marshal.ReleaseComObject(control); } catch { }
            lock (_gate)
            {
                _activeTier = 1;
                _loopbackPid = pid;
                _loopbackClient = client;
                _captureClient = capture;
            }
            ReleaseSessionMeter();
            ReleaseEndpointMeter();
            return;
        }

        if (meter is not null)
        {
            ReleaseSessionMeter();
            lock (_gate)
            {
                _activeTier = 2;
                _sessionControl = control;
                _sessionMeter = meter;
            }
            ReleaseEndpointMeter();
            return;
        }

        // Tier 3: default render endpoint global meter.
        if (_endpointMeter is null)
        {
            EnsureEndpointMeter();
        }
        lock (_gate)
        {
            _activeTier = 3;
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
    /// Enumerates active render sessions and picks the one whose session id /
    /// process name best matches the SMTC SourceAppId.
    /// </summary>
    private void TryFindTargetSession(
        string? target,
        ref int outPid,
        ref IAudioSessionControl2? outControl,
        ref IAudioMeterInformation? outMeter)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioSessionManager2? manager = null;

        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        try
        {
            enumerator = Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)!) as IMMDeviceEnumerator;
            if (enumerator is null)
            {
                return;
            }
            int hr = enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out device);
            if (hr != 0 || device is null)
            {
                return;
            }

            Guid sessionMgrIid = IID_IAudioSessionManager2;
            hr = device.Activate(ref sessionMgrIid, (int)CLSCTX_ALL, IntPtr.Zero, out object? mgrObj);
            if (hr != 0 || mgrObj is not IAudioSessionManager2 mgr)
            {
                return;
            }
            manager = mgr;

            IAudioSessionEnumerator? sessions = null;
            try
            {
                hr = manager.GetSessionEnumerator(out sessions);
                if (hr != 0 || sessions is null)
                {
                    return;
                }

                int count;
                if (sessions.GetCount(out count) != 0)
                {
                    return;
                }

                // Best (state==active, highest peak) browser session wins for browser targets.
                IAudioSessionControl2? bestControl = null;
                IAudioMeterInformation? bestMeter = null;
                int bestPid = -1;
                float bestPeak = -1f;
                int bestState = -1;

                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (sessions.GetSession(i, out IAudioSessionControl? controlObj) != 0 || controlObj is null)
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
                            if (controlObj is not IAudioSessionControl2 c2)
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

                            IAudioMeterInformation? m = GetSessionMeter(c2);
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

                    if (bestControl is not null && bestMeter is not null)
                    {
                        outControl = bestControl;
                        outMeter = bestMeter;
                        outPid = bestPid;
                        bestControl = null;
                        bestMeter = null;
                    }
                }
                finally
                {
                    if (bestControl is not null)
                    {
                        try { Marshal.ReleaseComObject(bestControl); } catch { }
                    }
                }
            }
            finally
            {
                if (sessions is not null) Marshal.ReleaseComObject(sessions);
            }
        }
        catch
        {
            // Fall through.
        }
        finally
        {
            if (manager is not null) Marshal.ReleaseComObject(manager);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static string GetSessionIdentifier(IAudioSessionControl2 c2)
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

    private static IAudioMeterInformation? GetSessionMeter(object c)
    {
        try
        {
            return c as IAudioMeterInformation;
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

        // 3) Browser AUMID prefixes (Chrome._crx_..., MSEdge._crx_...).
        foreach (string token in KnownTargetTokens(tLower))
        {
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
        if (targetLower.Contains("spotify")) return new[] { "spotify" };
        if (targetLower.Contains("chrome")) return new[] { "chrome" };
        if (targetLower.Contains("msedge") || targetLower.Contains("edge")) return new[] { "msedge", "msedgewebview2" };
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

    private void EnsureEndpointMeter()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)!) as IMMDeviceEnumerator;
            if (enumerator is null || enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out device) != 0 || device is null)
            {
                return;
            }
            Guid meterIid = IID_IAudioMeterInformation;
            if (device.Activate(ref meterIid, (int)CLSCTX_ALL, IntPtr.Zero, out object? obj) == 0
                && obj is IAudioMeterInformation meter)
            {
                lock (_gate)
                {
                    _endpointDevice = device;
                    _endpointMeter = meter;
                }
                return;
            }
        }
        catch
        {
            // ignore
        }
        finally
        {
            if (device is not null && _endpointDevice == null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private void CaptureMeterFrame()
    {
        IAudioMeterInformation? meter = null;
        lock (_gate)
        {
            meter = _activeTier == 2 ? _sessionMeter : _endpointMeter;
        }

        float peak = 0f;
        if (meter is not null)
        {
            try { if (meter.GetPeakValue(out peak) != 0) peak = 0f; } catch { peak = 0f; }
        }

        float level = Math.Clamp(peak, 0f, 1f);
        // Tier 2/3 has no spectrum; drive all bands from the overall level for visual continuity.
        PushFrame(new AudioFrame(level, level, level, level, level, false));

        _wake.Wait(15);
    }

    // =====================================================================
    //  Tier 1: Process loopback capture
    // =====================================================================

    private bool TryStartLoopback(int pid, out IAudioClientLoopback? client, out IAudioCaptureClient? capture)
    {
        client = null;
        capture = null;

        lock (_gate)
        {
            if (_loopbackPid != pid)
            {
                _loopbackFailed = 0;
            }
            if (_loopbackFailed != 0)
            {
                return false;
            }
        }

        try
        {
            // Activate the process-loopback IAudioClient on the virtual loopback device.
            var propVar = BuildProcessLoopbackActivationParams(pid);
            var completion = new ActivateCompletionHandler(propVar.blob.pBlobData);

            Guid audioClientIid = IID_IAudioClient;
            int hr = ActivateAudioInterfaceAsync(
                VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                ref audioClientIid,
                ref propVar,
                completion,
                out _);
            if (hr != 0)
            {
                completion.FreeActivationParams();
                MarkLoopbackFailed();
                return false;
            }

            // Wait for the async activation to finish and read the activated IAudioClient.
            IAudioClientLoopback? activated = null;
            if (!completion.Done.Wait(4000) || (activated = completion.Result) is null)
            {
                MarkLoopbackFailed();
                return false;
            }

            if (!TryInitializeLoopbackClient(activated, out IAudioCaptureClient? cap))
            {
                try { Marshal.ReleaseComObject(activated); } catch { }
                MarkLoopbackFailed();
                return false;
            }

            client = activated;
            capture = cap;
            return true;
        }
        catch
        {
            MarkLoopbackFailed();
            return false;
        }
    }

    private bool TryInitializeLoopbackClient(IAudioClientLoopback client, out IAudioCaptureClient? capture)
    {
        capture = null;
        try
        {
            // Shared-mode loopback with auto-conversion to our requested IEEE-float format.
            uint flags = AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            WAVEFORMATEX fmt = CreateWaveFormatEx(SampleRate, Channels);
            int hr = client.Initialize(
                AudioClientShareMode.Shared,
                flags,
                TimeSpanToHns(TimeSpan.FromMilliseconds(100)),
                0,
                ref fmt,
                IntPtr.Zero);
            if (hr != 0)
            {
                return false;
            }

            Guid captureIid = typeof(IAudioCaptureClient).GUID;
            hr = client.GetService(ref captureIid, out object? svc);
            if (hr != 0 || svc is not IAudioCaptureClient cap)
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
        IAudioClientLoopback? client;
        IAudioCaptureClient? capture;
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
        if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
        {
            // Device changed: tear down and allow a fresh loopback attempt next iteration.
            lock (_gate)
            {
                TeardownLoopback();
                _loopbackFailed = 0;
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
            if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
            {
                lock (_gate)
                {
                    TeardownLoopback();
                    _loopbackFailed = 0;
                }
                _wake.Wait(20);
                return;
            }
            if (hr != 0 || numFrames == 0)
            {
                break;
            }

            if ((bufferFlags & AUDCLNT_BUFFERFLAGS_SILENT) == 0 && dataPtr != IntPtr.Zero)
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
        BitReversalPermute(_fftReal, _fftImag, n);
        for (int size = 2; size <= n; size <<= 1)
        {
            double ang = (2.0 * Math.PI) / size;
            double wRe = Math.Cos(ang);
            double wIm = Math.Sin(ang);
            int half = size >> 1;
            for (int start = 0; start < n; start += size)
            {
                double curRe = 1.0;
                double curIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int even = start + k;
                    int odd = even + half;
                    double tr = (_fftReal[odd] * curRe) - (_fftImag[odd] * curIm);
                    double ti = (_fftReal[odd] * curIm) + (_fftImag[odd] * curRe);

                    _fftReal[odd] = _fftReal[even] - tr;
                    _fftImag[odd] = _fftImag[even] - ti;
                    _fftReal[even] += tr;
                    _fftImag[even] += ti;

                    double nextRe = (curRe * wRe) - (curIm * wIm);
                    curIm = (curRe * wIm) + (curIm * wRe);
                    curRe = nextRe;
                }
            }
        }

        double binWidth = SampleRate / (double)n;
        int bassEnd = Math.Max(2, (int)Math.Round(220.0 / binWidth));
        int midEnd = Math.Max(bassEnd + 1, (int)Math.Round(2000.0 / binWidth));
        int highEnd = Math.Min((n / 2) - 1, (int)Math.Round(10000.0 / binWidth));

        double bassSum = 0, midSum = 0, highSum = 0;
        int bassCount = 0, midCount = 0, highCount = 0;
        double norm = 2.0 / n;
        for (int b = 1; b <= highEnd; b++)
        {
            double mag = Math.Sqrt((_fftReal[b] * _fftReal[b]) + (_fftImag[b] * _fftImag[b])) * norm;
            if (b <= bassEnd) { bassSum += mag; bassCount++; }
            else if (b <= midEnd) { midSum += mag; midCount++; }
            else { highSum += mag; highCount++; }
        }

        float bassMean = bassCount > 0 ? (float)(bassSum / bassCount) : 0f;
        float midMean = midCount > 0 ? (float)(midSum / midCount) : 0f;
        float highMean = highCount > 0 ? (float)(highSum / highCount) : 0f;

        // Per-band adaptive auto-gain so bands stay vivid at any Spotify/system volume.
        float bassVal = NormalizeBand(bassMean, ref _envBass, 0.002f);
        float midVal = NormalizeBand(midMean, ref _envMid, 0.001f);
        float highVal = NormalizeBand(highMean, ref _envHigh, 0.0003f);

        // RMS level across the mono block.
        float rms = ComputeRms(mono);
        float level = Math.Clamp(rms * 5.0f, 0f, 1f);

        // Fast-slew smoothing for stable animation values.
        _smoothLevel += (level - _smoothLevel) * 0.45f;
        _smoothBass += (bassVal - _smoothBass) * 0.55f;
        _smoothMid += (midVal - _smoothMid) * 0.45f;
        _smoothHigh += (highVal - _smoothHigh) * 0.45f;
    }

    private static float NormalizeBand(float val, ref float env, float minFloor)
    {
        if (val < minFloor * 0.15f)
        {
            env = Math.Max(minFloor, env * 0.985f);
            return 0f;
        }

        env = val > env ? env + (val - env) * 0.35f : Math.Max(minFloor, env * 0.992f);
        float norm = Math.Clamp(val / Math.Max(minFloor, env), 0f, 1f);
        return MathF.Pow(norm, 1.25f);
    }

    private static float ComputeRms(float[] mono)
    {
        double sum = 0;
        for (int i = 0; i < mono.Length; i++)
        {
            sum += (double)mono[i] * mono[i];
        }
        return mono.Length == 0 ? 0f : (float)Math.Sqrt(sum / mono.Length);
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

    private static void BitReversalPermute(double[] re, double[] im, int n)
    {
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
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

    private void MarkLoopbackFailed()
    {
        lock (_gate)
        {
            _loopbackFailed = 1;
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

    private void ReleaseEndpointMeter()
    {
        lock (_gate)
        {
            if (_endpointMeter is not null) { try { Marshal.ReleaseComObject(_endpointMeter); } catch { } _endpointMeter = null; }
            if (_endpointDevice is not null) { try { Marshal.ReleaseComObject(_endpointDevice); } catch { } _endpointDevice = null; }
        }
    }

    // =====================================================================
    //  P/Invoke helpers
    // =====================================================================

    private static long TimeSpanToHns(TimeSpan ts) => ts.Ticks;

    private static WAVEFORMATEX CreateWaveFormatEx(int sampleRate, int channels)
    {
        // 32-bit IEEE float PCM.
        int blockAlign = channels * 4;
        int avgBytesPerSec = sampleRate * blockAlign;
        return new WAVEFORMATEX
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
    private static PROPVARIANT BuildProcessLoopbackActivationParams(int pid)
    {
        int structSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        int blobSize = structSize;
        var hGlobal = Marshal.AllocHGlobal(blobSize);

        var blob = new BLOB { cbSize = (uint)blobSize, pBlobData = hGlobal };
        var p = new PROPVARIANT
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

    [DllImport("Mmdevapi.dll", EntryPoint = "ActivateAudioInterfaceAsync")]
    private static extern int ActivateAudioInterfaceAsync(
        [In, MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [In] ref Guid iid,
        [In] ref PROPVARIANT activationParams,
        [In, MarshalAs(UnmanagedType.Interface)] IActivateAudioInterfaceCompletionHandler completionHandler,
        [Out] out IActivateAudioInterfaceAsyncOperation? activationOperation);

    private const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK =
        "VAD\\Process_Loopback";

    // ---- COM interfaces ----

    [ComImport]
    [Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F8-C261334DC5FD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(
            [In] IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClientLoopback
    {
        [PreserveSig] int Initialize(AudioClientShareMode shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, ref WAVEFORMATEX pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long hnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(AudioClientShareMode shareMode, ref WAVEFORMATEX pFormat, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint numFrames, out uint bufferFlags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint numFrames);
        [PreserveSig] int GetNextPacketSize(out uint packetLength);
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
    }

    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(ref Guid audioSessionGuid, int streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(ref Guid audioSessionGuid, int streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);
        [PreserveSig] int RegisterSessionNotification(IntPtr notification);
        [PreserveSig] int UnregisterSessionNotification(IntPtr notification);
        [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notification);
        [PreserveSig] int UnregisterDuckNotification(IntPtr notification);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl? session);
    }

    [ComImport]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr notification);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notification);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string sessionId);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string instanceId);
        [PreserveSig] int GetProcessId(out int processId);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }

    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr notification);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notification);
    }

    // ---- Value types ----

    private enum AudioClientShareMode
    {
        Shared,
        Exclusive,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public uint ActivationType;
        public PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_LOOPBACK_PARAMS
    {
        public uint TargetProcessId;
        public uint ProcessLoopbackMode;
    }

    // PROPVARIANT in x64-safe layout: vt at offset 0, cbSize at 8, pBlobData at 16.
    // For VT_BLOB the union is exactly BLOB { ULONG cbSize; BYTE *pBlobData; }.
    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public short vt;
        public short wReserved1;
        public short wReserved2;
        public short wReserved3;
        public BLOB blob;   // cbSize (8), pBlobData (16).
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLOB
    {
        public uint cbSize;
        public IntPtr pBlobData;
    }

    // ---------------------------------------------------------------------
    //  Managed completion handler. Must implement IAgileObject and marshal
    //  the async result onto the capture thread via a signal.
    // ---------------------------------------------------------------------
    private sealed class ActivateCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private IAudioClientLoopback? _result;
        private readonly ManualResetEventSlim _done = new(false);
        private IntPtr _activationParamsBlob;

        public ActivateCompletionHandler(IntPtr activationParamsBlob)
        {
            _activationParamsBlob = activationParamsBlob;
        }

        public ManualResetEventSlim Done => _done;

        public IAudioClientLoopback? Result => _result;

        /// <summary>Frees the PROPVARIANT blob only when the OS never consumed it (call failed).</summary>
        public void FreeActivationParams()
        {
            IntPtr p = Interlocked.Exchange(ref _activationParamsBlob, IntPtr.Zero);
            if (p != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(p);
            }
        }

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            // The OS has finished reading the activation parameters; free the blob now.
            FreeActivationParams();

            IAudioClientLoopback? result = null;
            try
            {
                if (activateOperation is not null)
                {
                    int hr = activateOperation.GetActivateResult(out int activateResult, out object? iface);
                    if (hr == 0 && activateResult == 0 && iface is IAudioClientLoopback c)
                    {
                        result = c;
                    }
                }
            }
            catch
            {
                result = null;
            }

            _result = result;
            _done.Set();
        }
    }
}
