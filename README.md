# RizoCast

RizoCast is a local, two-process media system for Windows that captures local
hardware (webcams, microphones, screen, IP cameras), composes multi-source
"virtual devices", serves them over RTSP, and lets a receiver record and
re-package them as low-latency DASH for browser playback — all on your own
machine or LAN, with no cloud and no database.

> **Status:** active development. The core capture → RTSP → record/DASH
> pipeline is functional and validated by host-smoke and integration tests.
> Authentication is **not** yet implemented (see [SECURITY.md](SECURITY.md)) —
> run RizoCast only on a trusted local network.

## Architecture

RizoCast runs as two cooperating processes:

| Process | Port | Responsibility |
| --- | --- | --- |
| **Source.Host** | `5444` | Capture hardware + encoder, RTSP server, local admin UI (`/admin`), Source API (`/api`). |
| **Receiver.Host** | `5080` | WebClient (browser UI), RTSP ingest, server-side recording, low-latency DASH packaging, typed Source-API proxy. |

```
Capture HW ─▶ Source.Host ─(RTSP)─▶ Receiver.Host ─▶ recording (MKV/fMP4)
                  │                       └────────▶ LL-DASH ─▶ WebClient (browser)
                  └─ Admin UI (/admin)
```

The stack is .NET 10 / ASP.NET Core (Kestrel) + React 19 / Vite / TypeScript
front-ends, built on `gstreamer-sharp` over GStreamer 1.29+. Storage is
file-based JSON config plus on-disk recordings and DASH segments — there is no
database.

### Key capabilities

- **Multi-source virtual devices** — compose up to four video sources plus
  audio into a single device with a computed layout, each exposed as its own
  RTSP mount.
- **Source types** — local capture devices, screen/desktop capture, and IP
  cameras (passthrough or decode-to-raw).
- **Optional privacy processing** — best-effort face blur and voice
  anonymization applied on the device output.
- **Hardware encoding** — AV1 / H.264 via NVENC, Quick Sync, AMF, or Media
  Foundation, with subprocess-isolated codec probing and software fallback.
- **Low-latency DASH** — chunked CMAF (fMP4) packaging targeting 2–4 s latency.

## Requirements

- Windows x64 (Windows 10/11).
- [.NET 10 runtime](https://dotnet.microsoft.com/) (framework-dependent
  deployment).
- GStreamer is **not** required on target machines — portable bundles ship a
  curated runtime alongside the executables.

For development, see `build/dev.cmd` and `build/check-prereqs.cmd`.

## Build & run

Portable Windows x64 distribution (see
[ADR-0013](docs/adr/0013-portable-distribution-windows-x64.md)):

```powershell
# Build the Source bundle (SourceAdminClient + dotnet publish + GStreamer runtime)
pwsh build/publish-source.ps1

# Build the Receiver bundle (WebClient + dotnet publish + GStreamer runtime)
pwsh build/publish-receiver.ps1
```

The output lands in `publish/source/` and `publish/receiver/`. Each bundle is
self-contained — double-click `Source.Host.exe` / `Receiver.Host.exe`, or use
the emitted `run.bat`. The Source bundle also emits
`install-service.bat` / `uninstall-service.bat` to run as a Windows Service.

Open the admin UI at `http://localhost:5444/admin` and the player at
`http://localhost:5080/`.

### Tests

```powershell
pwsh tests/run-source-tests.ps1 -Suite default
```

Integration tests are black-box: they spawn `Source.Host.exe` and probe it over
the HTTP API, RTSP wire, and disk artifacts. See [tests/README.md](tests/README.md).

## Documentation

| Topic | Location |
| --- | --- |
| Architecture (authoritative) | [`technical-design-document.md`](technical-design-document.md) |
| Architecture decisions (why) | [`docs/adr/`](docs/adr/) |
| Solution layout & namespaces | [`docs/solution-layout.md`](docs/solution-layout.md) |
| Config / DTO shapes | [`docs/contracts.md`](docs/contracts.md) |
| API endpoints | [`docs/api.md`](docs/api.md) |
| Hardware detection & encoding | [`docs/hardware-detection.md`](docs/hardware-detection.md), [`docs/hardware-encoding.md`](docs/hardware-encoding.md) |
| Changelog | [`CHANGELOG.md`](CHANGELOG.md) |

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) and our
[Code of Conduct](CODE_OF_CONDUCT.md).

## License

RizoCast's own source code is licensed under the
[Apache License 2.0](LICENSE).

Third-party components retain their own licenses — see [NOTICE](NOTICE) for the
full attribution list. Highlights:

- The bundled bindings under `libs/` (gstreamer-sharp, glib-sharp, gio-sharp)
  are an in-repo **LGPL-2.1** fork
  ([ADR-0022](docs/adr/0022-gstreamer-sharp-in-repo-fork.md)) derived from
  [upstream gstreamer-sharp](https://gitlab.freedesktop.org/gstreamer/gstreamer-sharp).
  The corresponding modified source (upstream tree plus RizoCast's patches) is
  available from the maintainer on request, per LGPL-2.1 §6. They are linked as
  separate, replaceable dynamic libraries, which is compatible with the
  Apache-2.0 application code.
- The face-detection models under `src/RizoCast.MediaCore.Source/models/` are
  MIT (YuNet) and a BSD-style OpenCV/Intel cascade.
- NuGet/npm dependencies are referenced (not vendored) and are all permissive
  (MIT / BSD / Apache-2.0).

**Distributing built bundles:** the portable distribution copies a curated
GStreamer runtime that is *not* part of this repository. It aggregates plugins
under their own licenses — including the **GPL** x264 plugin and, optionally,
the non-free Fraunhofer FDK-AAC plugin. The publish scripts emit a
`runtime/LICENSES/` directory with the applicable texts. For a purely permissive
binary distribution, exclude the x264 plugin and do not bundle FDK-AAC (hardware
H.264/AV1, OpenH264, and the AV1 encoders cover the same codecs). See
[NOTICE](NOTICE) for details.
