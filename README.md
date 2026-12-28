<div align="center">

<img src="icons/transparent.png" alt="" width="84" />

# Nothing X Desktop

**Lightweight desktop companion for Nothing and CMF earbuds & headphones (Windows, Linux, macOS).**

[![License](https://img.shields.io/badge/license-AGPL--3.0-242428?style=flat-square)](LICENSE)

</div>

Control ANC/transparency, EQ profiles, bass enhance, low latency, gestures, codec readout, per-app profiles, volume, and live battery telemetry from your desktop tray.

## Credits & Attribution

**Nothing X Desktop** is an AGPL-3.0 fork focused on aggressive binary-size and dependency optimization:

- Original app by [**MR-1124/Nothing-Ear-PC**](https://github.com/MR-1124/Nothing-Ear-PC)
- Community features (macOS support, per-app profiles, saved EQ, shortcuts, codec readout, case battery memory, auto-updater, Czech UI) by [**trelowney/Nothing-Ear-PC**](https://github.com/trelowney/Nothing-Ear-PC)
- Device web UI assets from [**radiance-project/ear-web**](https://github.com/radiance-project/ear-web)

Unofficial companion app — not affiliated with Nothing Technology Limited. Please report issues with this fork [here](https://github.com/iampaulc/Nothing-X-Desktop/issues).

## Size Optimizations vs Upstream

| Artifact | Before (`v2.4.0`) | Now | Reduction |
| --- | ---: | ---: | ---: |
| `ear-web/res/*.webp` (352 files) | 90.36 MiB | 5.91 MiB | **-93.5%** |
| `NothingEarPC-Portable-win-x64.exe` (self-contained) | 172.6 MiB | 84.6 MiB | **-51.0%** |
| `NothingEarPC-Portable-Slim-win-x64.exe` (framework-dependent) | — | **9.36 MiB** | **-94.6%** |

### What changed
1. **Replaced `Microsoft.Windows.SDK.NET.dll` (~22 MiB)** with direct Win32 Bluetooth P/Invoke (`bthprops.cpl` + `ws2_32.dll`) in `src/EarPC.Bluetooth/Win32RfcommTransport.cs`.
2. **Optimized `ear-web` WebP assets** via `scripts/optimize-ear-web.py` (capped at `512px` max, Lanczos, alpha preserved, WebP quality `82`).
3. **Bundled `ear-web/res/` into a single compressed `ear-web.zip` (7.26 MiB)** served thread-safely by `VirtualAssetRouter`.
4. **Added `NothingEarPC-Portable-Slim-win-x64.exe`** (`--no-self-contained`, single-file, requires .NET 10 Desktop Runtime) alongside the self-contained build.

## Build & Test (Windows)

```powershell
# Run unit tests
dotnet test src/EarPC.slnx -c Release --nologo

# Build release deliverables (requires Python + Pillow for WebP optimization)
./scripts/build-release.ps1
```

## License

Licensed under **AGPL-3.0-only** — see [LICENSE](LICENSE).
