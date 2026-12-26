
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

### [Sandbox/NuGet] Sandbox İçinde `NuGet.Config` Erişim Hatası (2026-12-26)
- **Belirti / Hata:** `Failed to read NuGet.Config due to unauthorized access. Path: 'C:\Users\dulun\AppData\Roaming\NuGet\NuGet.Config'`
- **Kök Neden:** Windows sandbox `AppData\Roaming\NuGet` okumasına izin vermiyor; `dotnet build`/`test` restore adımında takılıyor.
- **Çözüm / Kural:** `dotnet build` / `dotnet test` / `git checkout` komutlarını `BypassSandbox: true` ile çalıştır.
- **İlgili Alan:** `dotnet build`, `dotnet test`

### [OpenCode/Nemotron] NVIDIA NIM Model ID ve Uzun Oturum Stabilitesi (2026-12-26)
- **Belirti / Hata:** `nvidia-nim/nvidia/nemotron-3-ultra-550b-a55b` → `Function ... Not found`; uzun `-c` oturumlarında `opencode` `-1` ile düşüyor.
- **Kök Neden:** Bu hesapta Ultra erişilemiyor; çalışan provider öneki `nvidia/nvidia/...` (`nemotron-3.5-super-vl-120b-a12b` ve `nemotron-3.5-lightning-30b-a3b`).
- **Çözüm / Kural:** Büyük fazları kısa/temiz oturumlara böl; hızlı işlerde `nvidia/nvidia/nemotron-3.5-lightning-30b-a3b`, ağır refactor'da `nvidia/nvidia/nemotron-3.5-super-vl-120b-a12b` kullan.
- **İlgili Alan:** `opencode-delegate`
