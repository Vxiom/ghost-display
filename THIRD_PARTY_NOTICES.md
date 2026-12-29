# Third-Party Notices

Ghost Display incorporates or builds upon the following third-party software:

## 1. MikeTheTech Virtual Display Driver (MttVDD)
- **Upstream project:** https://github.com/VirtualDrivers/Virtual-Display-Driver (originally MikeTheTech Virtual Display Driver)
- **License:** MIT License
- **Component:** `driver/GhostMttVDD/MttVDD.dll` and `driver/GhostMttVDD/mttvdd.inf`
- **Modifications by Ghost Display:**
  - Discrete GPU selection hook (`0x18F8C`) honoring `C:\VirtualDisplayDriver\adapter.txt` and highest dedicated VRAM LUID.
  - Zero-copy frame export hook (`0x109A2`, `.ghcode` + `.ghimp`) calling `GhostIddExport.dll!GhostIdd_OnFrame`.
  - Dual-adapter hardware cursor isolation fix (`0xB91E`) replacing the shared named cursor event with an anonymous per-process event.

## 2. Vortice.Windows
- **Upstream project:** https://github.com/amerkoleci/Vortice.Windows
- **License:** MIT License (Copyright (c) Amer Koleci and Contributors)
- **Packages:** `Vortice.Direct3D11`, `Vortice.DXGI`, `Vortice.Direct2D1`, `Vortice.Mathematics`
