using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Machine / power source classification used to pick a target animation frame rate.
/// </summary>
public enum DeviceKind
{
    Desktop,
    Laptop,
}

/// <summary>
/// Detects the device form factor, power source, Windows Battery Saver state, GPU
/// capability and current display refresh rate, and derives a target animation FPS for
/// the audio-reactive controls:
///
///   Laptop on battery (or Battery Saver on)                     -> 30 FPS  (33 ms)
///   Laptop on AC, discrete GPU >= 2 GB VRAM,
///     display >= 90 Hz and high-refresh GPU tier (>= 4 GB)      -> 120 FPS (8 ms)
///   Laptop on AC, otherwise                                     -> 60 FPS  (16 ms)
///   Desktop, discrete GPU, >= 4 GB dedicated VRAM,
///     display >= 90 Hz                                          -> 120 FPS (8 ms)
///   Desktop, discrete GPU, >= 2 GB dedicated VRAM               -> 60 FPS  (16 ms)
///   Desktop, integrated / low-end / software                    -> 30 FPS  (33 ms)
///
/// A display refresh rate below 90 Hz (e.g. 60 Hz) caps the high-refresh tier at
/// 60 FPS, so a 60 Hz monitor never drives a 120 FPS render loop.
///
/// Power and Battery Saver changes arrive through <see cref="SystemEvents.PowerModeChanged"/>;
/// monitor / resolution / refresh-rate changes arrive through
/// <see cref="SystemEvents.DisplaySettingsChanged"/>. Both subscriptions are released in
/// <see cref="Dispose"/> and on <see cref="AppDomain.ProcessExit"/>.
/// </summary>
public sealed class PerformanceService : IDisposable
{
    /// <summary>Raised after the detected environment or target FPS changes.</summary>
    public event EventHandler? PerformanceChanged;

    private static readonly TimeSpan Fps30Interval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan Fps60Interval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan Fps120Interval = TimeSpan.FromMilliseconds(8);

    private const int Fps30 = 30;
    private const int Fps60 = 60;
    private const int Fps120 = 120;

    private const int HighRefreshThresholdHz = 90;

    private const long DiscreteVram2Gb = 2L * 1024 * 1024 * 1024;
    private const long DiscreteVram4Gb = 4L * 1024 * 1024 * 1024;

    private bool _subscribed;
    private bool _disposed;

    public PerformanceService()
    {
        DeviceKind = ClassifyDeviceKind(out bool deviceFromBatteryFlags);
        _deviceKindFromBatteryFlags = deviceFromBatteryFlags;

        RefreshPowerState();
        RefreshGpuCapability();
        RefreshDisplayRefreshRate();
        RecalculateTargetFps();
    }

    // ---------------------------------------------------------------------
    //  Public state
    // ---------------------------------------------------------------------

    /// <summary>Laptop (has an integrated battery) or Desktop.</summary>
    public DeviceKind DeviceKind { get; private set; }

    /// <summary>True when running on battery (no AC line power).</summary>
    public bool IsOnBattery { get; private set; }

    /// <summary>True when Windows Battery Saver is engaged.</summary>
    public bool IsBatterySaverOn { get; private set; }

    /// <summary>Dedicated video memory of the best discrete adapter in bytes (0 when unknown).</summary>
    public long DedicatedVideoMemoryBytes { get; private set; }

    /// <summary>True when a discrete GPU with at least 2 GB dedicated VRAM was detected via DXGI.</summary>
    public bool HasDiscreteGpu { get; private set; }

    /// <summary>True when WPF fell back to software rendering (RenderCapability.Tier == 0).</summary>
    public bool IsSoftwareRendering { get; private set; }

    /// <summary>Current display refresh rate in Hz (0 when it could not be determined).</summary>
    public int DisplayRefreshRateHz { get; private set; }

    /// <summary>True when the display refresh rate is at least 90 Hz.</summary>
    public bool IsHighRefreshDisplay => DisplayRefreshRateHz >= HighRefreshThresholdHz;

    /// <summary>Target animation frame rate (30, 60 or 120).</summary>
    public int TargetFps { get; private set; }

    /// <summary>Interval matching <see cref="TargetFps"/> (33 ms / 16 ms / 8 ms).</summary>
    public TimeSpan TargetInterval { get; private set; }

    /// <summary>Human-readable summary of the detected inputs and chosen FPS.</summary>
    public string DetectionSummary { get; private set; } = string.Empty;

    // ---------------------------------------------------------------------
    //  Lifecycle
    // ---------------------------------------------------------------------

    /// <summary>
    /// Starts listening for power-mode / Battery Saver and display-settings changes.
    /// Call once after construction.
    /// </summary>
    public void Start()
    {
        if (_disposed || _subscribed)
        {
            return;
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        _subscribed = true;
    }

    /// <summary>
    /// Re-reads the power state and display refresh rate and raises
    /// <see cref="PerformanceChanged"/> when the detected environment or chosen FPS changes.
    /// </summary>
    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        (int Fps, bool OnBattery, bool BatterySaver, int RefreshHz) before =
            (TargetFps, IsOnBattery, IsBatterySaverOn, DisplayRefreshRateHz);

        RefreshPowerState();
        RefreshDisplayRefreshRate();
        RecalculateTargetFps();

        if (before != (TargetFps, IsOnBattery, IsBatterySaverOn, DisplayRefreshRateHz))
        {
            PerformanceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Re-detects the GPU (e.g. after a display / adapter change).
    /// </summary>
    public void RefreshGpuCapability()
    {
        if (_disposed)
        {
            return;
        }

        GpuInfo gpu = GpuDetector.Detect();
        DedicatedVideoMemoryBytes = gpu.DedicatedVideoMemoryBytes;
        HasDiscreteGpu = gpu.HasDiscreteGpu;
        IsSoftwareRendering = gpu.IsSoftwareRendering;
    }

    /// <summary>
    /// Re-detects the current display refresh rate (e.g. after a monitor, mode or
    /// refresh-rate change).
    /// </summary>
    public void RefreshDisplayRefreshRate()
    {
        if (_disposed)
        {
            return;
        }

        DisplayRefreshRateHz = DisplayRefreshRateDetector.Detect();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Unsubscribe();
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        // SystemEvents is a static event root; release it even if the window never closed cleanly.
        Unsubscribe();
    }

    private void Unsubscribe()
    {
        if (!_subscribed)
        {
            return;
        }

        _subscribed = false;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
    }

    // ---------------------------------------------------------------------
    //  Power state (GetSystemPowerStatus + PowerModeChanged)
    // ---------------------------------------------------------------------

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // StatusChange = AC/DC switch, Battery Saver toggle or battery status change.
        // Resume/Suspend included so a topology change while asleep is picked up on wake.
        if (e.Mode is PowerModes.StatusChange or PowerModes.Resume or PowerModes.Suspend)
        {
            Refresh();
        }
    }

    // ---------------------------------------------------------------------
    //  Display refresh rate (EnumDisplaySettings + DisplaySettingsChanged)
    // ---------------------------------------------------------------------

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // A display mode change can also coincide with a GPU / power-topology change
        // (e.g. docking / undocking); re-read everything so the FPS stays in sync.
        (int Fps, bool OnBattery, bool BatterySaver, int RefreshHz, long Vram, bool Discrete, bool Software) before =
            (TargetFps, IsOnBattery, IsBatterySaverOn, DisplayRefreshRateHz,
             DedicatedVideoMemoryBytes, HasDiscreteGpu, IsSoftwareRendering);

        RefreshPowerState();
        RefreshGpuCapability();
        RefreshDisplayRefreshRate();
        RecalculateTargetFps();

        if (before != (TargetFps, IsOnBattery, IsBatterySaverOn, DisplayRefreshRateHz,
                       DedicatedVideoMemoryBytes, HasDiscreteGpu, IsSoftwareRendering))
        {
            PerformanceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RefreshPowerState()
    {
        if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS status))
        {
            // Neutral fallback: AC-powered desktop.
            DeviceKind = _deviceKindFromBatteryFlags ? DeviceKind : DeviceKind.Desktop;
            IsOnBattery = false;
            IsBatterySaverOn = false;
            return;
        }

        const byte Unknown = 255;
        const byte SaverBits = 0x60; // legacy BatteryFlag bits 0x20 | 0x40

        if (status.BatteryFlag != Unknown)
        {
            DeviceKind = HasBattery(status.BatteryFlag) ? DeviceKind.Laptop : DeviceKind.Desktop;
        }
        else
        {
            DeviceKind = _deviceKindFromBatteryFlags ? DeviceKind : DeviceKind.Desktop;
        }

        // ACLineStatus: 0 = offline (on battery), 1 = online, 255 = unknown. Unknown -> assume AC.
        IsOnBattery = status.ACLineStatus == 0;

        // SystemStatusFlag bit 0 = Windows Battery Saver ("Energy Saver") enabled.
        // Fall back to the legacy BatteryFlag saver bits only when no battery is detected.
        bool saver = (status.SystemStatusFlag & 0x01) != 0;
        if (!saver && status.BatteryFlag != Unknown && !HasBattery(status.BatteryFlag))
        {
            saver = (status.BatteryFlag & SaverBits) == SaverBits;
        }
        IsBatterySaverOn = saver;
    }

    /// <summary>True when a BatteryFlag value indicates the system has a battery (bit 0x80 = no system battery).</summary>
    private static bool HasBattery(byte batteryFlag) => batteryFlag != 255 && (batteryFlag & 0x80) == 0;

    // ---------------------------------------------------------------------
    //  Device detection
    // ---------------------------------------------------------------------

    private readonly bool _deviceKindFromBatteryFlags;

    private static DeviceKind ClassifyDeviceKind(out bool fromBatteryFlags)
    {
        fromBatteryFlags = false;
        if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS status))
        {
            return DeviceKind.Desktop;
        }

        if (status.BatteryFlag == 255)
        {
            // Unknown -> cannot prove a battery exists; treat as desktop.
            return DeviceKind.Desktop;
        }

        fromBatteryFlags = true;
        return HasBattery(status.BatteryFlag) ? DeviceKind.Laptop : DeviceKind.Desktop;
    }

    // ---------------------------------------------------------------------
    //  Target FPS
    // ---------------------------------------------------------------------

    private void RecalculateTargetFps()
    {
        // Hardware path: a 4 GB+ discrete GPU (not software-rendered) driving a >= 90 Hz panel
        // earns the 120 FPS tier. On a slower panel (e.g. 60 Hz) that tier is capped at 60 FPS
        // so the app never wastes GPU time rendering frames the display cannot show.
        bool highRefreshGpuTier =
            !IsSoftwareRendering &&
            HasDiscreteGpu &&
            DedicatedVideoMemoryBytes >= DiscreteVram4Gb;

        int fps;

        if (DeviceKind == DeviceKind.Laptop)
        {
            if (IsOnBattery || IsBatterySaverOn)
            {
                fps = Fps30;
            }
            else if (highRefreshGpuTier && IsHighRefreshDisplay)
            {
                fps = Fps120;
            }
            else
            {
                fps = Fps60;
            }
        }
        else if (IsSoftwareRendering || !HasDiscreteGpu)
        {
            fps = Fps30;
        }
        else if (highRefreshGpuTier)
        {
            // High-refresh tier: 120 FPS only on >= 90 Hz displays, otherwise 60 FPS.
            fps = IsHighRefreshDisplay ? Fps120 : Fps60;
        }
        else if (DedicatedVideoMemoryBytes >= DiscreteVram2Gb)
        {
            fps = Fps60;
        }
        else
        {
            fps = Fps30;
        }

        TargetFps = fps;
        TargetInterval = fps switch
        {
            Fps120 => Fps120Interval,
            Fps60 => Fps60Interval,
            _ => Fps30Interval,
        };

        DetectionSummary = string.Format(
            CultureInfo.InvariantCulture,
            "{0}, {1}, BatterySaver={2}, DiscreteGpu={3}, VRAM={4}MB, Software={5}, Display={6}Hz, Target={7}FPS/{8}ms",
            DeviceKind,
            IsOnBattery ? "Battery" : "AC",
            IsBatterySaverOn,
            HasDiscreteGpu,
            DedicatedVideoMemoryBytes / (1024 * 1024),
            IsSoftwareRendering,
            DisplayRefreshRateHz,
            TargetFps,
            (int)TargetInterval.TotalMilliseconds);
    }

    // ---------------------------------------------------------------------
    //  Display refresh rate detection (Win32 EnumDisplaySettings)
    // ---------------------------------------------------------------------

    private static class DisplayRefreshRateDetector
    {
        private const int EnumCurrentSettings = -1;

        /// <summary>
        /// Returns the refresh rate in Hz of the current display mode, or 0 when it cannot
        /// be determined.
        /// </summary>
        public static int Detect()
        {
            DEVMODE dm = default;
            dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();

            if (!EnumDisplaySettings(null, EnumCurrentSettings, ref dm))
            {
                return 0;
            }

            // The display driver reports the active mode's refresh rate in dmDisplayFrequency.
            // 0 or 1 means the driver could not supply it -> unknown.
            return dm.dmDisplayFrequency > 1 ? (int)dm.dmDisplayFrequency : 0;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplaySettings(
            string? lpszDeviceName,
            int iModeNum,
            ref DEVMODE lpDevMode);

        // Win32 DEVMODEW layout (wingdi.h), 156 bytes:
        //   dmDeviceName[32] (WCHAR) .. dmFields (DWORD), then a union:
        //   printer branch: dmPosition (POINTL) / dmDisplayOrientation (DWORD) / dmDisplayFixedOutput (DWORD)
        //   display branch: dmPosition (POINTL) / dmDisplayOrientation (DWORD) / dmDisplayFixedOutput (DWORD)
        //   (all 4-byte fields up to dmDisplayFixedOutput), then 2-byte fields from dmColor on.
        // From dmColor onward the fields are 2-byte aligned (no padding between shorts), and the
        // display-branch tail after dmFormName[32] is: dmLogPixels (WORD), dmBitsPerPel (DWORD),
        // dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency (all DWORD), then
        // dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2,
        // dmPanningWidth, dmPanningHeight (all DWORD).
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmDeviceName;
            public ushort dmSpecVersion;
            public ushort dmDriverVersion;
            public ushort dmSize;
            public ushort dmDriverExtra;
            public uint dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public uint dmDisplayOrientation;
            public uint dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmFormName;
            public ushort dmLogPixels;
            public uint dmBitsPerPel;
            public uint dmPelsWidth;
            public uint dmPelsHeight;
            public uint dmDisplayFlags;
            public uint dmDisplayFrequency;
            public uint dmICMMethod;
            public uint dmICMIntent;
            public uint dmMediaType;
            public uint dmDitherType;
            public uint dmReserved1;
            public uint dmReserved2;
            public uint dmPanningWidth;
            public uint dmPanningHeight;
        }
    }

    // ---------------------------------------------------------------------
    //  Win32 P/Invoke
    // ---------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    // ---------------------------------------------------------------------
    //  DXGI GPU detection (with RenderCapability.Tier fallback)
    // ---------------------------------------------------------------------

    private readonly struct GpuInfo
    {
        public long DedicatedVideoMemoryBytes { get; init; }
        public bool HasDiscreteGpu { get; init; }
        public bool IsSoftwareRendering { get; init; }

        public static GpuInfo None => new()
        {
            DedicatedVideoMemoryBytes = 0,
            HasDiscreteGpu = false,
            IsSoftwareRendering = true,
        };
    }

    private static class GpuDetector
    {
        private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

        private const uint DxgiAdapterFlagSoftware = 2;

        public static GpuInfo Detect()
        {
            // WPF render tier: 0 = software, 1 = partial acceleration, 2 = full.
            int tier = RenderCapability.Tier >> 16;
            bool softwareRendering = tier == 0;

            long bestDedicatedBytes = 0;
            bool dxgiSucceeded = TryEnumerateAdaptersViaDxgi(out bestDedicatedBytes);

            if (!dxgiSucceeded)
            {
                // Fallback: no DXGI. Without VRAM data, assume discrete only when WPF reports
                // at least Tier 2 and hardware acceleration is active (capped at 60 FPS).
                return new GpuInfo
                {
                    DedicatedVideoMemoryBytes = 0,
                    HasDiscreteGpu = !softwareRendering && tier >= 2,
                    IsSoftwareRendering = softwareRendering,
                };
            }

            return new GpuInfo
            {
                DedicatedVideoMemoryBytes = bestDedicatedBytes,
                HasDiscreteGpu = bestDedicatedBytes >= DiscreteVram2Gb,
                IsSoftwareRendering = softwareRendering,
            };
        }

        private static bool TryEnumerateAdaptersViaDxgi(out long bestDedicatedBytes)
        {
            bestDedicatedBytes = 0;
            IDXGIFactory1? factory = null;

            try
            {
                Guid iid = IID_IDXGIFactory1;
                int hr = CreateDXGIFactory1(ref iid, out factory);
                if (hr < 0 || factory is null)
                {
                    return false;
                }

                for (uint index = 0; ; index++)
                {
                    int enumHr = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
                    if (enumHr < 0 || adapter is null)
                    {
                        // DXGI_ERROR_NOT_FOUND ends the enumeration.
                        break;
                    }

                    try
                    {
                        if (adapter.GetDesc1(out DXGI_ADAPTER_DESC1 desc) >= 0)
                        {
                            // Skip the Microsoft Basic Render Driver (WARP / software adapter).
                            if ((desc.Flags & DxgiAdapterFlagSoftware) == 0)
                            {
                                long vram = (long)(ulong)desc.DedicatedVideoMemory;
                                if (vram > bestDedicatedBytes)
                                {
                                    bestDedicatedBytes = vram;
                                }
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (factory is not null)
                {
                    Marshal.ReleaseComObject(factory);
                }
            }
        }

        [DllImport("dxgi.dll", SetLastError = true)]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1? ppFactory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public long AdapterLuid;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public long AdapterLuid;
            public uint Flags;
        }

        // Only EnumAdapters1 / GetDesc1 / Release are called. The vtable order below must match
        // the DXGI COM interfaces exactly, slot for slot:
        //   IDXGIObject  : SetPrivateData, SetPrivateDataInterface, GetPrivateData, GetParent   (4)
        //   IDXGIFactory : EnumAdapters, MakeWindowAssociation, GetWindowAssociation,
        //                  CreateSwapChain, CreateSoftwareAdapter                             (5)
        //   IDXGIFactory1: EnumAdapters1, IsCurrent                                            (2)
        //   IDXGIAdapter : EnumOutputs, GetDesc, CheckInterfaceSupport                         (3)
        //   IDXGIAdapter1: GetDesc1                                                            (1)
        // Declaring any slot wrong makes the call land on the wrong vtable entry and crashes.
        [ComImport]
        [Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, out IntPtr data);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);

            [PreserveSig] int EnumAdapters(uint adapter, out IntPtr adapters);
            [PreserveSig] int MakeWindowAssociation(IntPtr windowHandle, uint flags);
            [PreserveSig] int GetWindowAssociation(out IntPtr windowHandle);
            [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
            [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);

            [PreserveSig] int EnumAdapters1(uint adapter, out IDXGIAdapter1? dxgiAdapter);
            [PreserveSig] int IsCurrent();
        }

        [ComImport]
        [Guid("29038f61-3839-4626-91fd-086879011a05")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, out IntPtr data);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);

            [PreserveSig] int EnumOutputs(uint output, out IntPtr outputPtr);
            [PreserveSig] int GetDesc(out DXGI_ADAPTER_DESC desc);
            [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);

            [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
        }
    }
}
