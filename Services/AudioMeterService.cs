using System;
using System.Runtime.InteropServices;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Ultra-lightweight, zero-allocation Windows Core Audio peak meter
/// (IMMDeviceEnumerator + IAudioMeterInformation). Reads the real-time
/// output peak (0..1) from the default render endpoint with negligible CPU.
/// </summary>
public sealed class AudioMeterService : IDisposable
{
    private IAudioMeterInformation? _meter;
    private bool _disposed;

    public AudioMeterService()
    {
        TryInitialize();
    }

    public float GetPeakLevel()
    {
        if (_disposed)
        {
            return 0f;
        }

        if (_meter is null)
        {
            TryInitialize();
            if (_meter is null)
            {
                return 0f;
            }
        }

        try
        {
            int hr = _meter.GetPeakValue(out float peak);
            if (hr == 0)
            {
                return Math.Clamp(peak, 0f, 1f);
            }

            // Endpoint may have changed (e.g. headphones plugged in); re-acquire lazily next call.
            ReleaseMeter();
        }
        catch
        {
            ReleaseMeter();
        }

        return 0f;
    }

    private void TryInitialize()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            int hr = enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out device);
            if (hr != 0 || device is null)
            {
                return;
            }

            Guid iid = typeof(IAudioMeterInformation).GUID;
            hr = device.Activate(ref iid, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out object? obj);
            if (hr == 0 && obj is IAudioMeterInformation meter)
            {
                _meter = meter;
            }
        }
        catch
        {
            ReleaseMeter();
        }
        finally
        {
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private void ReleaseMeter()
    {
        if (_meter is not null)
        {
            try { Marshal.ReleaseComObject(_meter); } catch { }
            _meter = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseMeter();
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        int GetPeakValue(out float pfPeak);
    }
}
