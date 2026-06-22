# 0012. gstreamer-sharp acquisition: NuGet (`GstSharpBundle`) + system-installed native runtime

- Date: 2026-05-13
- Status: Superseded by [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md)

## Context

[ADR-0001](0001-gstreamer-sharp-no-native-bridge.md) pinned `gstreamer-sharp` as the only media stack but left *how the binary lands on disk* open. Phase 1a plan §Assumptions originally proposed committing a commit-pinned `gstreamer-sharp.dll` under `build/lib/gstreamer-sharp/`, but the operator vetoed committing an LGPL-2.1 binary into the repository (see master tracker blockers log, 2026-05-13). Until W3 (hardware detection) starts the choice was deferred.

The three candidates from `build/lib/gstreamer-sharp/README.md`:

1. **NuGet** — pull bindings as a managed package. No upstream-built official package targets GStreamer 1.24. The community option is [`GstSharpBundle`](https://www.nuget.org/packages/GstSharpBundle) (1.24.3-preview6, .NET 8+, LGPL-2.1), maintained by `aligungr` ([repo](https://github.com/aligungr/GstSharpBundle)).
2. **Local reproducible build** — clone `gitlab.freedesktop.org/gstreamer/gstreamer-sharp`, `meson setup`, copy the produced DLL. Reliable but adds Meson/Ninja to the dev toolchain and a build step to every fresh clone.
3. **Commit binary + LICENSE.LGPL-2.1** — operator-vetoed.

Constraints that drove the call:

- GStreamer **1.24+** is required (Phase 1a §Prerequisites — `dashsink2`, modern AV1 plugins).
- The repo already requires operators to install GStreamer 1.24+ system-wide (verified by `build/check-prereqs.cmd` and packaged into the publish step per CLAUDE.md §Build).
- A *single* required SDK target — .NET 10 — should not balloon into "also install Meson/Ninja/MSVC C runtime" just to get the C# bindings.
- The binding surface we touch (`Gst.DeviceMonitor`, `Gst.ElementFactory`, `Gst.Pipeline`, `Gst.RTSPServer.*`) is API-stable across the 1.18 → 1.24 line — the GStreamer C# bindings have not had breaking renames in years — so even a "preview" 1.24 wrapper is acceptable as long as it is pinned.

## Decision

- Reference **`GstSharpBundle 1.24.3-preview6`** via `PackageReference` from `RizoCast.Source` (and later `RizoCast.MediaCore.*` / `RizoCast.Receiver` projects). Pin in `Directory.Packages.props`; no floating versions.
- Do **not** take the companion `GstSharpBundle.Windows.X64` runtime package. Plugin coverage of that runtime is undocumented, and we already require a system-installed GStreamer 1.24+ runtime — that install is the authoritative source of every plugin we depend on (`nvav1enc`, `qsvav1enc`, `svtav1enc`, `nvh264enc`, `qsvh264enc`, `mfh264enc`, `x264enc`, `opusenc`, `avenc_aac`, `dashsink2`, `rtpav1pay`/`rtph264pay`/`rtpopuspay`/`rtpmp4apay`, `gst-rtsp-server`).
- `build/check-prereqs.cmd` keeps its `gst-inspect-1.0` and runtime-on-PATH checks; the `gstreamer-sharp.dll` file-existence check is removed because the binding now arrives via NuGet restore.
- Publish scripts (when they land) bundle the system GStreamer runtime/plugins, not the NuGet `Bundle.Windows.X64`. The bindings DLL ships as part of the publish output via standard `dotnet publish` resolution.

## Consequences

- **No LGPL binary in the repo.** Compliance is satisfied by the standard NuGet license-acknowledgement path (LGPL-2.1 is the package's published license).
- **Preview-status risk.** `GstSharpBundle` is in `1.24.3-preview6` and authored by a single community maintainer; an abandoned or breaking upstream is possible. Mitigations: (a) version pin in `Directory.Packages.props` so an upstream yank doesn't break a clean build, (b) NuGet caches the binary locally — even if the package vanishes, every developer who has restored it once keeps the bits in `~/.nuget/packages/`, (c) if upstream stalls we revisit Option 2 (local meson build) in a successor ADR, not by silently swapping the reference.
- **Native runtime path stays operator-provisioned.** `gst-inspect-1.0` on PATH continues to be the prerequisite gate. This keeps plugin selection in the operator's hands (vendor SDKs like NVENC/QSV must come from a system GStreamer install anyway).
- **Documentation churn.** `build/lib/gstreamer-sharp/README.md` is rewritten to reflect "acquired via NuGet". Phase 1a plan §Assumptions and the master tracker blockers row are closed.
- **No bridge layer.** ADR-0001 stays in force; we add a NuGet reference, not a new project.

See: [ADR-0001](0001-gstreamer-sharp-no-native-bridge.md), Phase 1a plan §Assumptions, master tracker §Blockers (2026-05-13 "gstreamer-sharp acquisition strategy"), `build/lib/gstreamer-sharp/README.md`.
