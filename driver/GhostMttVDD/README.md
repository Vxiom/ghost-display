# GhostMttVDD — Modified Zero-Copy Virtual Display Driver

`GhostMttVDD` is Ghost Display's modified x64 UMDF v2 Indirect Display Driver (`IddCx 1.2`) derived from **MikeTheTech Virtual Display Driver (`MttVDD` v11.30.4.434)** and paired with **`GhostIddExport.dll`** for zero-copy cross-process frame transport.

## Included Files

| File | Purpose |
|---|---|
| `MttVDD.dll` | Unsigned x64 UMDF Indirect Display Driver with Ghost Display's 3 patches applied (`241,152` bytes) |
| `GhostIddExport.dll` | Companion native DLL exported via `.ghimp` that publishes swapchain frames into triple-buffered keyed-mutex DXGI shared textures |
| `mttvdd.inf` | Updated INF (`DriverVer = 12/27/2026,11.30.4.438`) deploying both `MttVDD.dll` and `GhostIddExport.dll` to `%SystemRoot%\System32\drivers\UMDF\` |
| `vdd_settings.xml` | Default virtual display configuration (`60/90/120/144/165/244 Hz`, hardware cursor enabled) |
| `install_driver.ps1` | Elevated installer that generates/trusts a machine-local signing certificate, signs the driver + catalog, installs via `pnputil`, and registers `Root\MttVDD` |
| `uninstall_driver.ps1` | Elevated uninstaller removing `Root\MttVDD` devices, OEM DriverStore packages, and the local signing cert |

## Summary of Binary & Driver Modifications

1. **Discrete GPU Selection & Dual-dGPU Guard (file offset `0x18F8C`)**
   Detours adapter selection to respect `C:\VirtualDisplayDriver\adapter.txt` / explicit dGPU friendly name and highest dedicated VRAM adapter LUID rather than silently binding to an integrated GPU or failing across multi-instance WUDF hosts.
2. **Zero-Copy Frame Export Hook (file offset `0x109A2`, sections `.ghcode` + `.ghimp`)**
   Patches `IddCxSwapChainReleaseAndAcquireBuffer` handling to call `GhostIddExport.dll!GhostIdd_OnFrame(IDDCX_SWAPCHAIN, ID3D11Device*, IDXGISurface*)` inside the driver process.
   When a Ghost Display mirror consumer heartbeat is active (`Global\GhostDisplay_IddSlots_v1`), `GhostIddExport.dll` copies each new frame GPU-to-GPU via `ID3D11DeviceContext::CopyResource` into triple-buffered `D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX` textures and signals `Global\GhostDisplay_IddEvt_<slot>`. When no consumer is active, it returns immediately with near-zero overhead.
3. **Dual-Adapter Hardware Cursor Collision Fix (file offset `0xB91E`)**
   Replaces the global named cursor event (`"VirtualDisplayDriverMouse"`) with an anonymous per-process event (`xor r9d, r9d`), preventing cross-process `WUDFHost.exe` cursor collisions when running isolated multi-monitor `Root\MttVDD` adapters.

> Source scripts and C++ code for `GhostIddExport.dll` and the PE patches live in `driver/GhostIddExport/`.

## Why Local Certificate Signing Is Used (Secure Boot Compatible)

Windows User-Mode Driver Framework (UMDF) drivers (`MttVDD.dll`) do **not** require Windows Test Signing Mode (`bcdedit /set testsigning on`) or disabling Secure Boot, unlike kernel-mode `.sys` drivers. Any valid code-signing certificate whose public key is trusted in `LocalMachine\Root` and `LocalMachine\TrustedPublisher` is accepted by Windows PnP and WUDF.

For public security, the binaries distributed in this repository are **unsigned (`NotSigned`)** and contain zero embedded certificates or private keys. At install time, `install_driver.ps1` generates a non-exportable 2048-bit RSA SHA-256 certificate local to that single machine, trusts only its public certificate, generates `MttVDD.cat`, signs the binaries + catalog locally, and installs via `pnputil`.

## License & Attribution

`MttVDD` upstream Virtual Display Driver is copyright MikeTheTech and licensed under the MIT License. See `THIRD_PARTY_NOTICES.md` in the repository root.
