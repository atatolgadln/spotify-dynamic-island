
### [COM/WASAPI] Per-App Process Loopback & Audio Session Interop (2026-12-21)
- **Belirti / Hata:** `AudioMeterService` tüm tier'larda `0.0` döndü veya `IAudioSessionControl2` cast'i `false` verdi.
- **Kök Neden:** `[ComImport]` metotlarında `[PreserveSig]` eksikti (CLR `int` dönüşünü ekstra `[out, retval]` sandı); `IAudioSessionControl2` GUID'i yanlış (`BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D` olmalı) ve loopback device path `VAD\Process_Loopback` olmalı.
- **Çözüm / Kural:** Tüm HRESULT döndüren `[ComImport]` metotlarına `[PreserveSig]`, `LPWSTR` çıkışlara `[MarshalAs(UnmanagedType.LPWStr)]` ekle; FFT bandlarını sabit çarpan yerine per-band auto-gain ile normalize et.
- **İlgili Alan:** `Services/AudioMeterService.cs`

### [Sandbox/.NET] `dotnet` CLI Telemetry Registry Hatası (2026-12-22)
- **Belirti / Hata:** `System.Security.SecurityException: Requested registry access is not allowed` (`Microsoft.DotNet.Cli.Telemetry.DeviceIdGetter`)
- **Kök Neden:** Windows sandbox içinde `dotnet` CLI telemetri cihaz ID'si okumak için registry'ye erişmeye çalışınca çöküyor.
- **Çözüm / Kural:** Sandbox içinde `dotnet` çalıştırmadan önce `$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'` ortam değişkenini set et.
- **İlgili Alan:** `dotnet build` / `SpotifyDynamicIsland.sln`
