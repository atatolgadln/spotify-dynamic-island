using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SpotifyDynamicIsland.Services.Interop;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Adjusts the per-session volume of the active media app via WASAPI audio sessions
/// (<see cref="Services.Interop.AudioCom.ISimpleAudioVolume"/>), matching the audio session whose
/// process owns the active media session. Every step falls back gracefully: if WASAPI is
/// unavailable, the app/process cannot be found, or the session has no volume control, the
/// call simply returns false and nothing changes. Volume control is a convenience and must
/// never surface errors as failures.
/// </summary>
public sealed class VolumeService : IDisposable
{
    private const float VolumeStep = 0.05f; // 5%
    private const float MinVolume = 0.0f;
    private const float MaxVolume = 1.0f;
    private const int DataFlowRender = 0; // eRender
    private const int RoleConsole = 0;    // eConsole

    /// <summary>Fired with the new volume percentage (0..100) after a successful adjustment.</summary>
    public event Action<int>? VolumeChanged;

    /// <summary>
    /// Adjusts the volume of the audio session belonging to <paramref name="sourceAppName"/>
    /// by <paramref name="deltaPercent"/> percentage points, clamped to 0..100%.
    /// Returns true when a matching session was found and the volume was set.
    /// </summary>
    public bool AdjustVolume(string? sourceAppName, double deltaPercent)
    {
        if (string.IsNullOrWhiteSpace(sourceAppName))
        {
            return false;
        }

        var target = sourceAppName.Trim();

        try
        {
            using var scope = new EnumerationScope();
            if (!scope.TryGetVolumeSession(target, out var volume, out var currentLevel) || volume is null)
            {
                return false;
            }

            // volume ownership was transferred to the caller by the scope.
            var nextLevel = Math.Clamp(currentLevel + (float)(deltaPercent / 100.0), MinVolume, MaxVolume);
            var eventContext = Guid.Empty;
            int hr = volume.SetMasterVolume(nextLevel, ref eventContext);
            if (hr < 0)
            {
                Marshal.ReleaseComObject(volume);
                return false;
            }

            VolumeChanged?.Invoke((int)Math.Round(nextLevel * 100.0));
            Marshal.ReleaseComObject(volume);
            return true;
        }
        catch
        {
            // WASAPI sessions can transiently disappear (app closed, device switched).
            return false;
        }
    }

    /// <summary>Discovers the active media app's audio session and its current simple volume.</summary>
    private sealed class EnumerationScope : IDisposable
    {
        private readonly object? _enumerator;
        private readonly object? _device;
        private readonly object? _manager;
        private readonly object? _sessions;

        public EnumerationScope()
        {
            try
            {
                _enumerator = CoCreateInstance<AudioCom.IMMDeviceEnumerator>(AudioCom.CLSID_MMDeviceEnumerator);
                if (_enumerator is null)
                {
                    return;
                }

                int hr = ((AudioCom.IMMDeviceEnumerator)_enumerator).GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out var device);
                _device = device;
                if (hr < 0 || device is null)
                {
                    return;
                }

                hr = ((AudioCom.IMMDevice)device).Activate(AudioCom.IID_IAudioSessionManager2, (int)AudioCom.CLSCTX_ALL, IntPtr.Zero, out var managerObj);
                _manager = managerObj;
                if (hr < 0 || managerObj is null)
                {
                    return;
                }

                var manager = (AudioCom.IAudioSessionManager2)managerObj;
                hr = manager.GetSessionEnumerator(out var sessionsObj);
                _sessions = sessionsObj;
                if (hr < 0 || sessionsObj is null)
                {
                    return;
                }
            }
            catch
            {
                // COM may be unavailable on this machine/version.
                Release(_sessions);
                Release(_manager);
                Release(_device);
                Release(_enumerator);
                throw;
            }
        }

        public bool TryGetVolumeSession(string targetAppName, out AudioCom.ISimpleAudioVolume? volume, out float currentLevel)
        {
            volume = null;
            currentLevel = 0.0f;

            if (_sessions is null)
            {
                return false;
            }

            var sessions = (AudioCom.IAudioSessionEnumerator)_sessions;
            if (sessions.GetCount(out int count) < 0)
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                if (sessions.GetSession(i, out var sessionObj) < 0 || sessionObj is null)
                {
                    continue;
                }

                try
                {
                    if (TryMatchSession(sessionObj, targetAppName, out volume, out currentLevel))
                    {
                        // Ownership of the volume interface is transferred to the caller.
                        return true;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(sessionObj);
                }
            }

            return false;
        }

        private bool TryMatchSession(object sessionObj, string targetAppName,
            out AudioCom.ISimpleAudioVolume? volume, out float currentLevel)
        {
            volume = null;
            currentLevel = 0.0f;

            var session2 = (AudioCom.IAudioSessionControl2)sessionObj;
            if (session2.GetProcessId(out int pid) < 0)
            {
                return false;
            }

            string? processName;
            try
            {
                processName = Process.GetProcessById(pid).ProcessName;
            }
            catch
            {
                return false;
            }

            if (!string.Equals(processName, targetAppName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (session2.GetSessionInstanceIdentifier(out var instanceId) < 0 || string.IsNullOrWhiteSpace(instanceId))
            {
                return false;
            }

            Guid sessionGuid;
            try
            {
                sessionGuid = ParseInstanceGuid(instanceId);
            }
            catch
            {
                return false;
            }

            return TryOpenVolume(sessionGuid, out volume, out currentLevel);
        }

        private bool TryOpenVolume(Guid sessionGuid, out AudioCom.ISimpleAudioVolume? volume, out float currentLevel)
        {
            volume = null;
            currentLevel = 0.0f;

            if (_manager is null)
            {
                return false;
            }

            var manager = (AudioCom.IAudioSessionManager2)_manager;
            if (manager.GetSimpleAudioVolume(ref sessionGuid, 0, out IntPtr volumePtr) < 0 || volumePtr == IntPtr.Zero)
            {
                return false;
            }

            AudioCom.ISimpleAudioVolume volumeIf;
            try
            {
                volumeIf = (AudioCom.ISimpleAudioVolume)Marshal.GetObjectForIUnknown(volumePtr);
            }
            finally
            {
                Marshal.Release(volumePtr);
            }

            if (volumeIf.GetMasterVolume(out float level) < 0)
            {
                Marshal.ReleaseComObject(volumeIf);
                return false;
            }

            volume = volumeIf;
            currentLevel = Math.Clamp(level, MinVolume, MaxVolume);
            return true;
        }

        private static Guid ParseInstanceGuid(string instanceId)
        {
            // Instance identifiers look like "{0.0.0.00000000}.{12345678-1234-1234-1234-1234567890ab}".
            var lastDot = instanceId.LastIndexOf('.');
            if (lastDot < 0 || lastDot == instanceId.Length - 1)
            {
                throw new FormatException("Invalid audio session instance identifier.");
            }

            var guidText = instanceId.Substring(lastDot + 1).Trim();
            if (guidText.StartsWith("{", StringComparison.Ordinal) && guidText.EndsWith("}", StringComparison.Ordinal))
            {
                guidText = guidText[1..^1];
            }

            return new Guid(guidText);
        }

        public void Dispose()
        {
            Release(_sessions);
            Release(_manager);
            Release(_device);
            Release(_enumerator);
        }

        private static void Release(object? comObject)
        {
            if (comObject is not null)
            {
                Marshal.ReleaseComObject(comObject);
            }
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, [MarshalAs(UnmanagedType.IUnknown)] object? pUnkOuter, uint dwClsContext, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    private static T CoCreateInstance<T>(Guid clsid) where T : class
    {
        Guid iid = typeof(T).GUID;
        int hr = CoCreateInstance(ref clsid, null, AudioCom.CLSCTX_ALL, ref iid, out var obj);
        if (hr < 0 || obj is null)
        {
            throw new InvalidOperationException($"CoCreateInstance failed for {typeof(T).Name} (hr=0x{hr:X8}).");
        }

        return (T)obj;
    }

    public void Dispose()
    {
    }
}
