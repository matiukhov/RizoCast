# 0001. gstreamer-sharp as the sole media stack, no native bridge

- Date: 2026-05-13
- Status: Accepted

## Context

Early architecture variants assumed a native C bridge (`RizoCast.GstBridge`) on top of the GStreamer C API with an MSVC/CMake toolchain. This added a separate DLL, an ABI layer between managed and native code, required an MSVC build environment, and complicated packaging.

Alternatives:
1. Native C bridge — maximum control, but toolchain overhead.
2. `gstreamer-sharp` managed bindings — the GStreamer ecosystem standard, .NET-only build.
3. Mixed (managed on Receiver, native on Source) — no operational gain.

## Decision

`gstreamer-sharp` (bindings to GStreamer 1.24+) is the sole media stack. `gst-rtsp-server-sharp` is used for the RTSP server. The native C bridge is removed from the roadmap.

## Consequences

- Layers: `Host → RizoCast.Source|Receiver → RizoCast.MediaCore.* → gstreamer-sharp → GStreamer`.
- MSVC and CMake are not required.
- Packaging — packs only managed assemblies + GStreamer runtime/plugins.
- Dependency on the stability of the `gstreamer-sharp` NuGet pairing to a specific GStreamer branch (Open Issue in the TDD).
- Lifetime management: the pipeline is owned by a managed wrapper with `IAsyncDisposable`, shutdown transitions to `NULL` state before process exit.

See TDD §Stack & Dependencies, §Component Deep Dive `RizoCast.MediaCore.*`.
