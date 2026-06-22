# gstreamer-sharp acquisition

**Status: resolved — current state is [ADR-0022](../../../docs/adr/0022-gstreamer-sharp-in-repo-fork.md) (in-repo fork). The prior NuGet pin in [ADR-0012](../../../docs/adr/0012-gstreamer-sharp-acquisition-via-nuget.md) is Superseded.**

The C# bindings come from an **in-repo fork** of upstream
`gitlab.freedesktop.org/gstreamer/gstreamer subprojects/gstreamer-sharp` (built against
system GStreamer 1.29.1, MSVC x86_64), patched at `sources/custom/MiniObject.cs` to fix a
ref-leak in every `GstMiniObject` subclass (`Sample`/`Buffer`/`Memory`/`Message`/`Caps`/etc.).
Produced DLLs (`gstreamer-sharp.dll`, `glib-sharp.dll`, `gio-sharp.dll`) live in
`<repo>/libs/` and are referenced via `<Reference HintPath="..."/>` from
`src/RizoCast.MediaCore.Source/*.csproj` and `src/RizoCast.Source/*.csproj`.

The native GStreamer 1.29+ runtime is operator-provisioned on PATH (verified by
`build/check-prereqs.cmd`) or bundled via `build/publish-source.ps1` (ADR-0013). We
deliberately do **not** take any companion runtime NuGet — plugin coverage of `GstSharpBundle.Windows.X64`
was undocumented (when that pin was active) and we already require the full plugin set
(NVENC/QSV/MediaFoundation/FFmpeg/dashsink2/RTP payloaders/gst-rtsp-server).

This directory is empty by design. The earlier proposals (commit binary, local meson
build) are documented in ADR-0012 (Superseded) and ADR-0022 (Accepted) for posterity.

## Portable distribution mode (ADR-0013)

For end-user (non-dev) machines, `build/publish-source.ps1` produces a Win x64 bundle
that includes a curated subset of the system GStreamer runtime in `publish/source/runtime/`.
On those machines no system GStreamer install is required — `GstRuntime.EnsureInitialized`
detects the sibling `runtime/` folder via `AppContext.BaseDirectory` and points PATH +
`GST_PLUGIN_PATH_1_0` at it before calling `Gst.Application.Init`. See
[ADR-0013](../../../docs/adr/0013-portable-distribution-windows-x64.md) for layout,
whitelist rationale, and the MUST/SHOULD plugin tiers used by the post-publish
`gst-inspect-1.0` self-check.

ADR-0022 (this file's primary reference) replaces ADR-0012 for the bindings side:
managed DLLs live in `<repo>/libs/` (built from in-repo fork), no NuGet package, no
companion runtime NuGet. The native runtime path is unchanged from ADR-0013.
