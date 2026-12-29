<div align="center">

<img src="assets/icon-256.png" alt="Ghost Display Icon" width="128" height="128" />

# Ghost Display

**Zero-Copy Hybrid-GPU Desktop Offloader & Windows Memory/CPU Optimizer for Windows 11**

[![Platform](https://img.shields.io/badge/Windows%2011-x64%20(22H2%2B)-0078D4?style=flat-square&logo=windows11&logoColor=white)](https://github.com/Vxiom/ghost-display/releases)
[![Runtime](https://img.shields.io/badge/.NET-8.0%20Self--Contained-512BD4?style=flat-square&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Graphics](https://img.shields.io/badge/D3D11%20%2F%20DXGI-Zero--Copy%20IDD-76B900?style=flat-square)](driver/GhostMttVDD/README.md)
[![Driver](https://img.shields.io/badge/UMDF%20v2-MttVDD%20%2B%20GhostIddExport-2B5B84?style=flat-square)](driver/GhostMttVDD/README.md)
[![License](https://img.shields.io/badge/License-MIT-blue?style=flat-square)](LICENSE)

</div>

---

## What Ghost Display Is For

On **MUX-less hybrid-GPU laptops** (Intel UHD / AMD Radeon iGPU + NVIDIA RTX / AMD discrete GPU), physical laptop panels and HDMI/USB-C ports are wired directly to the **integrated GPU**. That forces Windows' Desktop Window Manager (`dwm.exe`), Acrylic/Mica blur effects, multi-monitor composition, animated wallpapers, and high-refresh desktop motion through the power- and memory-starved iGPU — spiking iGPU 3D load, causing DWM frame stutters, and burning system RAM on `dwm.exe` shared GPU allocations even while your discrete GPU sits mostly idle.

**Ghost Display** solves this without hardware switches or MUX chips:
1. It spins up a discrete-GPU-backed virtual display using a **modified UMDF Virtual Display Driver (`MttVDD.dll` + `GhostIddExport.dll`)**.
2. It parks the physical display surface safely out of the way and mirrors the dGPU virtual display onto your physical monitor(s) at **native resolution and refresh rate (up to 144+ Hz)** via zero-copy keyed-mutex DXGI shared textures and D3D11 GPU blits.
3. All desktop composition runs on the dedicated GPU while your physical panels stay alive, responsive, cursor-accurate, and protected by a separate watchdog process.

---

## Who It's For

- **Hybrid-GPU Laptop Owners (MUX-less Optimus / Switchable Graphics):** Offload `dwm.exe`, Acrylic/Glass UI blur, browser video, and 120–144+ Hz multi-monitor desktop rendering onto your NVIDIA RTX / AMD dGPU.
- **High-Refresh Multi-Monitor Users:** Drive multiple screens concurrently at native refresh rates (e.g. `1920×1080 @ 144 Hz` + `1366×768 @ 60 Hz`) with isolated per-adapter `WUDFHost.exe` instances and hardware cursor isolation.
- **8 GB – 16 GB Windows 11 Users:** Built-in optional **Boost** suite reclaims kernel pool / file cache bloat, enables native Windows Memory Compression (ZRAM), monitors `dwm.exe` Shared GPU leaks, and prioritizes your foreground window — without touching your dGPU VRAM or locking processes with fragile hard caps.
- **Live Wallpaper & Translucent Overlay Users:** Includes bridge support for Glass/Notch overlays and live wallpaper capture (such as NotchPixel and Wallpaper Engine) and lock-screen/UAC desktop continuity.

---

## Verified Metrics (Before vs After)

Measured on an **Intel Core i5-12450H · Intel UHD Graphics + NVIDIA GeForce RTX 4050 Laptop (6 GB) · 8 GB DDR4 · Windows 11 (26100)** driving **2 monitors simultaneously (`1920×1080 @ 144 Hz` + `1366×768 @ 60 Hz`)**:

### Desktop Compositing & Mirror Performance

| Metric | Normal Mode (Before) | Ghost Mode (After) | Improvement |
|---|---:|---:|---|
| **Intel iGPU DWM 3D Load** | `22.1%` | **`1.4% – 2.0%`** | **`~92%` reduction** |
| **Intel iGPU Total 3D Load** | `58.8%` | **`1.8% – 2.4%`** | **`~96%` reduction** |
| **Primary Display (`1920×1080 @ 144 Hz`)** | iGPU-composited | **`135 – 143 FPS` sustained** | **`0.22–0.28 ms` copy · `0.12–0.16 ms` present · `0` lost** |
| **Secondary Display (`1366×768 @ 60 Hz`)** | iGPU-composited | **`60 FPS` locked** | **`0.31–0.40 ms` copy · `0.55–0.98 ms` present · `0` lost** |
| **RTX 4050 DWM / Total / Power / Temp** | `0% / P8 / 3.0 W` | **`1.9–2.2%` DWM · `~15 W` · `52 °C`** | Clean dGPU offload within thermal headroom |

### Memory & OS Boost (`8 GB DDR4` System Impact)

All RAM & CPU optimizations live under **Boost** as **optional toggles** with 1-click **Restore** backups (zero dGPU VRAM usage added):

| Subsystem | Before Optimization | After Optimization | Delta |
|---|---:|---:|---|
| **`GhostDisplay.App` Working Set** | `126 – 200 MB` | **`51.6 – 55.8 MB`** | **`−65% to −72%` smaller** |
| **System File Cache** | `1,328.7 MB` | **`162.5 MB`** | **`−1,166 MB` reclaimed** |
| **Kernel Paged + NonPaged Pools** | `976.1 MB` | **`696.8 MB`** | **`−279 MB` reclaimed** |
| **`dwm.exe` Shared GPU Memory** | `1,077.5 – 1,497.1 MB` | **`606.5 MB`** | **`−471 to −890 MB` reclaimed** |
| **Windows Memory Compression (ZRAM)** | `OFF (0 MB)` | **`ON (~302.7 MB active store)`** | ~3× in-RAM compression active |
| **Idle Background Bloat Services** | Running | **Paused (11 services)** | **`107.7 MB` freed at boot** |

> *Honest note on 8 GB systems:* On a `7.71 GB` machine running dual monitors + Ghost Mode + heavy browsers (`1+ GB`) + IDEs (`0.8+ GB`), total physical RAM still reflects open foreground apps, while the OS/DWM/app optimizations prevent pagefile thrashing by freeing **~1.5+ GB** of kernel, cache, and shared-GPU overhead.

---

## How It Works (Zero-Copy Architecture + Modified Driver)

```mermaid
flowchart LR
    DWM["Windows DWM (dwm.exe)<br/>Compositing on dGPU"] --> VDD["Modified MttVDD.dll<br/>(Isolated WUDFHost per display)"]
    VDD -- "0x109A2 hook (.ghcode/.ghimp)<br/>CopyResource only" --> EXP["GhostIddExport.dll<br/>Triple-Buffered Shared Textures"]
    EXP -- "KeyedMutex + Global Event<br/>Zero CPU Readback" --> MIR["GhostDisplay Mirror Engine<br/>D3D11 Blit + Cursor Renderer"]
    MIR -- "144 Hz / 60 Hz Native" --> PHY["Physical Displays<br/>(Laptop Panel + External Monitor)"]
```

Ghost Display ships its modified **Zero-Copy Virtual Display Driver** in [`driver/GhostMttVDD/`](driver/GhostMttVDD/README.md) (based on MikeTheTech `MttVDD`, MIT):

1. **Discrete GPU Adapter Selection (`0x18F8C`)** — Binds virtual displays explicitly to your dedicated GPU via `adapter.txt` / highest dedicated VRAM adapter LUID instead of accidentally attaching to the iGPU.
2. **Zero-Copy Frame Export Hook (`0x109A2` via `.ghcode` & `.ghimp`)** — Invokes `GhostIddExport.dll!GhostIdd_OnFrame` directly inside the UMDF swapchain acquisition path, copying frames GPU-to-GPU into named triple-buffered `SHARED_NTHANDLE | KEYEDMUTEX` textures when Ghost Mode is actively mirroring.
3. **Dual-Adapter Hardware Cursor Fix (`0xB91E`)** — Replaces the global `"VirtualDisplayDriverMouse"` named event with an anonymous per-process event so multiple isolated virtual adapters never collide on hardware cursor state.
4. **No Test Signing / Secure Boot Compatible** — Because `MttVDD` is a user-mode UMDF v2 driver (not kernel `.sys`), `install_driver.ps1` generates a non-exportable machine-local code-signing certificate at install time, trusts only the public `.cer` in `LocalMachine\Root` + `TrustedPublisher`, creates `MttVDD.cat`, signs the binaries locally, and registers `Root\MttVDD` via Windows SetupAPI.

---

## Core Features

- **One-Click Ghost Mode & Multi-Monitor Mirroring** — Automatically splits and isolates virtual adapters per physical monitor, configures matching refresh rates/DPI/rotation, parks physical monitors safely, and mirrors with ultra-low `0.2–0.4 ms` GPU copy latency.
- **Smart Auto-Pause Guards** — Automatically pauses on battery power, pauses when fullscreen DirectX/Vulkan games launch (with customizable exclusions list), and safely restores displays on user lock/sleep.
- **Lock-Screen & UAC Continuity (`GhostDisplay.Watchdog`)** — Optional Windows service keeps mirroring active across lock screen and elevation prompts.
- **Boost Tab (All Optional + Reversible)** —
  - *Automatic Memory Saver* — Soft-trims unused background memory above threshold.
  - *Idle App ZRAM Compression* — Strict allowlist non-locking soft trim (`WS` trim only — zero hard quota deadlocks) pushing idle hidden apps into Windows Memory Compression.
  - *OS Kernel & ZRAM Compression* — Audits and restores clean Windows 11 Memory Management keys + enables `MemoryCompression` and `PageCombining` with JSON backup/restore.
  - *Automatic CPU Optimizer* — Prioritizes foreground app responsiveness and reins in idle background CPU hogs.
  - *DWM Shared-GPU Leak Watch & Background Service Hygiene* — Detects shared-GPU memory bloat and pauses unused bloatware services with 1-click Restore.
- **Live Before-vs-After Compare Tab** — Side-by-side real-time FPS, 1% lows, frame delay, stutters, per-monitor telemetry, iGPU/dGPU loads, temps, wattage, and exportable text report.

---

## Installation

### Option 1: Windows Installer *(Recommended)*

1. Download **`GhostDisplay-Setup-1.0.0.exe`** from the [Releases](https://github.com/Vxiom/ghost-display/releases) page.
2. Run the installer as Administrator.
3. Keep **"Install modified Zero-Copy Virtual Display Driver (MttVDD + GhostIddExport) [Recommended]"** checked — it installs the self-contained `.NET 8` app and configures the UMDF driver automatically (no separate `.NET` runtime download required).
4. Open **Ghost Display** and click **Turn On Ghost Mode**.

### Option 2: Portable Bundle

Download **`GhostDisplay-1.0.0-win-x64-portable.zip`** from [Releases](https://github.com/Vxiom/ghost-display/releases), extract it, run `driver\GhostMttVDD\Install-Driver.bat` as Administrator once, then launch `GhostDisplay.App.exe`.

### Option 3: Build From Source

Requires **.NET 8 SDK** on Windows 10/11 (`x64`):

```powershell
git clone https://github.com/Vxiom/ghost-display.git
cd ghost-display
dotnet build GhostDisplay.sln -c Release
dotnet publish src\GhostDisplay.App\GhostDisplay.App.csproj -c Release -r win-x64 --self-contained true -o dist\app
dotnet publish src\GhostDisplay.Watchdog\GhostDisplay.Watchdog.csproj -c Release -r win-x64 --self-contained true -o dist\app
```

Install the driver separately (elevated PowerShell):

```powershell
powershell -ExecutionPolicy Bypass -File driver\GhostMttVDD\install_driver.ps1
```

---

## Safety & Reversibility

- **Out-of-Process Watchdog (`GhostDisplay.Watchdog.exe`)** — Monitors `GhostDisplay.App` via heartbeats and automatically restores your physical display topology from `restore_state.json` if the app ever crashes or terminates unexpectedly.
- **Emergency Reset Display Button** — Available right in the title bar to immediately revert to normal physical displays.
- **Zero Orphan System Tweaks** — Every registry, service, and GPU preference change writes a JSON snapshot in `%LOCALAPPDATA%\GhostDisplay\` (`os_memory_backup.json`, `bloat_service_backup.json`, `gpu_prefs_backup.json`) with 1-click **Restore** buttons in the UI and clean removal via the uninstaller (`uninstall_driver.ps1`).

---

## FAQ

### Can you force Windows DWM (`dwm.exe`) onto an NVIDIA RTX or AMD dGPU on a MUX-less laptop?
Windows Graphics Settings and NVIDIA Control Panel cannot move `dwm.exe` off displays physically wired to your integrated GPU. Ghost Display works around MUX-less Optimus / Switchable Graphics wiring by creating a discrete-GPU-backed virtual display (`MttVDD + GhostIddExport`), compositing the entire Windows 11 desktop on your dedicated GPU, and mirroring the finished frames onto your physical screen(s) at native refresh rates up to 144+ Hz.

### How do I fix high Intel UHD Graphics DWM 3D usage and Acrylic/Mica stutter on hybrid laptops?
On hybrid laptops driving high-refresh panels, dual monitors, Acrylic/Mica glass blur, or animated wallpapers, `dwm.exe` can peg Intel UHD 3D utilization (`22.1%` DWM / `58.8%` total iGPU 3D in baseline testing) and cause desktop hitching. Engaging Ghost Mode shifts desktop compositing onto the discrete GPU, cutting Intel iGPU DWM 3D load to **`1.4% – 2.0%`** and total iGPU load to **`1.8% – 2.4%`**.

### Does Ghost Display add latency, reduce gaming FPS, or require Test Signing / disabling Secure Boot?
- **Latency:** Zero-copy keyed-mutex DXGI shared textures keep GPU blit latency at **`0.22 – 0.40 ms`** (`0` lost frames sustained at `144 Hz` and `60 Hz`).
- **Gaming & Battery:** Built-in auto-pause disengages Ghost Mode automatically for fullscreen games (with customizable exclusions) and when running on battery power.
- **Secure Boot:** Because `MttVDD` is a user-mode **UMDF v2** driver rather than a kernel `.sys` driver, `install_driver.ps1` generates and trusts a machine-local signing certificate cleanly with **Secure Boot enabled** and **no Test Signing Mode**.

### How does Ghost Display reduce `dwm.exe` Shared GPU Memory and RAM bloat on 8 GB – 16 GB laptops?
Ghost Display's own working set stays at **`51.6 – 55.8 MB`**, while the optional, reversible **Boost** tab removes restrictive kernel Memory Management registry caps, enables Windows Memory Compression (ZRAM) + Page Combining, watches `dwm.exe` Shared GPU allocations (`1,077–1,497 MB → 606.5 MB`), and pauses idle bloatware services without adding extra dGPU VRAM usage.

### Is it safe and completely reversible?
Yes. Out-of-process `GhostDisplay.Watchdog.exe` monitors heartbeats and automatically restores your physical monitor topology if the app ever crashes, a **Reset Display** button sits in the title bar, every OS/service/GPU tweak writes a JSON backup in `%LOCALAPPDATA%\GhostDisplay\` with 1-click **Restore** buttons, and the Windows uninstaller / `uninstall_driver.ps1` removes the virtual adapter and local certificate cleanly.

---

## Credits & License

- Built by **Vxiom** — released under the [MIT License](LICENSE).
- Modified virtual display driver builds upon **MikeTheTech Virtual Display Driver (`MttVDD`)** (MIT License) and **Vortice.Windows** (MIT License). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
