# RizoCast Source - portable Win x64 publish (ADR-0013).
#
# Produces a self-contained-on-disk folder that runs on a target Windows 10/11 x64 host
# with .NET 10 runtime pre-installed and no GStreamer/MSI install of any kind. The
# publish output bundles:
#   - framework-dependent dotnet publish of Source.Host (win-x64)
#   - SourceAdminClient (Vite build emits into wwwroot/admin)
#   - a *curated* subset of GStreamer 1.29.x MSVC x64 runtime (~120-150 MB).
#     The in-repo gstreamer-sharp fork is built against 1.29.x (ADR-0022); no
#     coarse version gate — a broken plugin surfaces when the host first loads
#     it at runtime (manual gate step).
#   - OpenCvSharp natives + face-blur model assets (ADR-0035), verified post-publish
#   - CONDITIONALLY, when -CudaRedistDir / CUDA12_REDIST_DIR is set: the gstnvcodec plugin
#     plus ABI-matched CUDA-12 redist DLLs (nvrtc/nvjpeg, optionally nvJitLink) so portable
#     NVENC (nvh264enc/nvav1enc) shadows the operator's CUDA via runtime/bin PATH-prepend.
#     Skipped (with a warning) for non-NVIDIA publishes. See ADR-0049.
#   - runtime/LICENSES/ directory satisfying LGPL-2.1 (GStreamer) + Apache-2.0 (OpenCV/OpenCvSharp)
#     + MIT (YuNet model) redistribution + (when NVENC bundled) NVIDIA CUDA EULA notice
#     (kept under runtime/ alongside the DLLs it covers, not at the bundle root)
#   - run.bat convenience launcher
#   - install-service.bat / uninstall-service.bat — register/remove the same portable
#     EXE as a Windows Service via sc.exe (TDD §Hosting modes; Phase 3)
#
# Source of GStreamer bits: this dev machine's existing system install resolved via
# the GSTREAMER_1_0_ROOT_MSVC_X86_64 environment variable (default location:
# C:\Program Files\gstreamer\1.0\msvc_x86_64). No network downloads, no MSI invocation.
# The CUDA-12 redist DLLs are sourced separately from -CudaRedistDir /
# CUDA12_REDIST_DIR (operator-provisioned CUDA-12.x redistributable), not from the
# GStreamer install — copy-from-provisioned-path, neither committed nor downloaded (ADR-0049).
#
# Strategy: explicit whitelist (not wholesale copy). Every DLL is named in
# $RuntimeBinFiles / $PluginFiles / $SupportLibFiles. Versioned upstream libraries
# (libffi-X, libavcodec-N, openssl) use wildcards because GStreamer rev-bumps the
# soname suffix across releases. No post-publish plugin self-check is run: the old
# gst-inspect MUST-tier loop wasted minutes and gave false-green (it never exercises
# the lazily-loaded media-plane plugins where missing DLLs actually surface).
# Real validation = running Source.Host against the bundle (manual gate step).
#
# See: ADR-0013 (docs/adr/0013-portable-distribution-windows-x64.md).

[CmdletBinding()]
param(
    # Override the GStreamer source root. Defaults to GSTREAMER_1_0_ROOT_MSVC_X86_64 env
    # var, then to the canonical MSI install location. Set this on machines where
    # multiple GStreamer versions coexist and you need a specific one.
    [string]$GStreamerRoot,

    # Override the publish destination. Default: <repo>/publish/source.
    [string]$OutputDir,

    # Skip the npm build step. Useful when iterating on the publish script itself and
    # the SourceAdminClient bundle in wwwroot/admin is already current.
    [switch]$SkipFrontend,

    # Directory holding the CUDA 12.x redistributable DLLs (nvrtc64_120_0.dll +
    # nvrtc-builtins64_12*.dll + nvjpeg64_12.dll, optionally nvJitLink_120_0.dll) used to
    # bundle portable NVENC (gstnvcodec). Resolution order: this param → CUDA12_REDIST_DIR
    # env var → the in-house default D:\cuda12-redist\bin. NVENC is therefore bundled by
    # default (operator decision 2026-06-02: hardware encoders always published from the
    # provisioned redist). Per ADR-0049: these ABI-matched CUDA-12 DLLs in runtime/bin let
    # GstRuntime's PATH-prepend shadow the operator's CUDA. Pass an empty string
    # (-CudaRedistDir '') to opt out and publish a software-only (non-NVENC) bundle.
    [string]$CudaRedistDir
)

$ErrorActionPreference = 'Stop'

# In-house provisioned CUDA-12.x redist bin folder. Operator decision 2026-06-02:
# hardware encoders (NVENC) are published by default, so this is the fallback when
# neither -CudaRedistDir nor CUDA12_REDIST_DIR is supplied (ADR-0049). Edit this if
# the provisioned redist moves; opt out per-publish with -CudaRedistDir ''.
$DefaultCudaRedistDir = 'D:\cuda12-redist\bin'

# Capture whether -CudaRedistDir was explicitly bound at SCRIPT scope. Resolve-CudaRedistDir
# runs in its own scope where $PSBoundParameters is the function's (always empty), so the
# explicit-vs-default distinction (including the "-CudaRedistDir '' to opt out" path) must be
# read here while we still see the script's bound parameters.
$CudaRedistDirExplicit = $PSBoundParameters.ContainsKey('CudaRedistDir')

# Repo root = parent of build/ directory containing this script.
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $RepoRoot

# -------------------- Whitelist ----------------------------------------------------
# Keep these lists in dependency-graph order: core gstreamer → glib stack → support
# libs → ffmpeg suite → plugin-specific libs. The order does not affect copy
# correctness but makes auditing easier.

# Core gstreamer libraries (runtime/bin). Every plugin DLL links to some subset of
# these; missing any of them surfaces as a DllNotFoundException when the host (or the
# operator's gst-inspect-1.0) first loads the dependent plugin on the target machine.
$RuntimeBinFiles = @(
    # gstreamer core + base subsystems
    'gstreamer-1.0-0.dll',
    'gstbase-1.0-0.dll',
    'gstcontroller-1.0-0.dll',
    'gstnet-1.0-0.dll',
    # media-type subsystems pulled in by capture/encode/RTP/RTSP
    'gstvideo-1.0-0.dll',
    'gstaudio-1.0-0.dll',
    'gstapp-1.0-0.dll',
    'gsttag-1.0-0.dll',
    'gstpbutils-1.0-0.dll',
    'gstriff-1.0-0.dll',
    'gstfft-1.0-0.dll',
    'gstallocators-1.0-0.dll',
    'gstinsertbin-1.0-0.dll',
    # codec helpers (h264parse, av1parse rely on these)
    'gstcodecparsers-1.0-0.dll',
    'gstcodecs-1.0-0.dll',
    # RTP/RTSP family
    'gstrtp-1.0-0.dll',
    'gstrtsp-1.0-0.dll',
    'gstsdp-1.0-0.dll',
    'gstrtspserver-1.0-0.dll',
    # DASH / adaptive streaming
    'gstadaptivedemux-1.0-0.dll',
    'gsturidownloader-1.0-0.dll',
    'gstisoff-1.0-0.dll',
    'gstmpegts-1.0-0.dll',
    # Windows GPU acceleration helpers used by nvcodec / qsv / mediafoundation /
    # d3d11 plugin DLLs even when their *primary* element isn't used.
    # gstd3d12-1.0-0.dll + gstd3dshader-1.0-0.dll: previously omitted on the theory
    # that RizoCast pipelines don't use D3D12 paths. That assumption was wrong —
    # bundled plugins (gstd3d11 / gstmediafoundation / gstqsv / gstnvcodec)
    # `LoadLibrary` these DLLs at plugin init for shader compilation + optional
    # D3D12 surface bridges. When absent from the bundle the Windows loader walks
    # PATH and finds the operator's dev install (D:\gstreamer\1.0\msvc_x86_64\bin),
    # producing two copies of GStreamer/glib in one process and deterministic
    # heap corruption (AV in ntdll heap manager ~100ms after rtsp-server-bound,
    # diagnosed 2026-05-17). These DLLs stay whitelisted so the bundle is
    # self-sufficient and never depends on the operator's PATH at runtime.
    'gstd3d11-1.0-0.dll',
    'gstd3d12-1.0-0.dll',
    'gstd3dshader-1.0-0.dll',
    'gstdxva-1.0-0.dll',
    'gstcuda-1.0-0.dll',
    'gstgl-1.0-0.dll',
    'gstwinrt-1.0-0.dll',
    'gstanalytics-1.0-0.dll',
    # WebRTC subsystem library. RizoCast does NOT use WebRTC elements, but the
    # GstSharpBundle managed bindings (see ADR-0012) reference Gst.WebRTC.* in
    # the static constructor of Gst.Application — specifically
    # `Gst.WebRTC.WebRTCSessionDescription.get_GType()` p/invokes
    # `gst_webrtc_session_description_get_type` from this DLL. Without it,
    # `Gst.Application.Init()` throws TypeInitializationException → DllNotFoundException
    # on the very first managed gstreamer-sharp call — i.e. this DLL is REQUIRED at
    # managed-init time even though RizoCast uses no WebRTC element. The transitive
    # deps of gstwebrtc are only gstreamer + gstsdp, both already listed above.
    'gstwebrtc-1.0-0.dll'
)

# GLib stack + low-level support libraries. GStreamer is GObject all the way down so
# this set is non-negotiable. Names use wildcards where upstream soname changes
# across releases (libffi-7 vs libffi-8, intl-8 vs intl-9, openssl 1.1 vs 3.x).
$SupportLibFiles = @(
    'glib-2.0-0.dll',
    'gobject-2.0-0.dll',
    'gmodule-2.0-0.dll',
    'gio-2.0-0.dll',
    'libwinpthread-1.dll',
    'libiconv-2.dll',
    'intl-*.dll',
    'ffi-*.dll',
    'pcre2-8-0.dll',
    'z-1.dll',
    'orc-0.4-0.dll',
    # XML for DASH manifest serialisation, RTSP TLS via OpenSSL.
    # Upstream MSVC ships `xml2-16.dll` (no `lib` prefix). Wildcard also covers
    # any future soversion bump.
    'xml2-*.dll',
    'libssl-*-x64.dll',
    'libcrypto-*-x64.dll',
    # SRTP for RTSP TLS placeholder. SRT (Secure Reliable Transport, separate
    # from SRTP) is out-of-scope until/unless we publish an SRT egress; re-add
    # `srt-*.dll` (and `gstsrt.dll` to PluginFiles) when needed.
    'srtp2-*.dll'
)

# Plugin-specific upstream libraries that GStreamer's encoder/muxer plugin DLLs link
# against. Each entry is justified by the plugin that needs it.
$PluginLibFiles = @(
    # gstx264 → x264 encoder library. Build pins the soversion in the filename
    # (x264-157, x264-164, ...). Upstream MSVC has no `lib` prefix — pattern is
    # `x264-*.dll`.
    'x264-*.dll',
    # dav1d runtime — AV1 decode (gstdav1d), soversion-safe wildcard
    'dav1d*.dll',
    # gstopus → libopus codec.
    'opus-0.dll',
    # NOTE: SVT-AV1 (SvtAv1Enc.dll + gstsvtav1.dll) is intentionally absent.
    # Upstream GStreamer MSVC bundle does not ship it; bundled SW AV1 encoder
    # is rav1e instead (gstrav1e.dll, self-contained — no extra lib entry
    # needed). See ADR-0014 (rav1e SW-AV1 substitution).
    # gstlibav (avenc_aac) → FFmpeg suite. Versions track ffmpeg release cadence.
    'avcodec-*.dll',
    'avfilter-*.dll',
    'avformat-*.dll',
    'avutil-*.dll',
    'swresample-*.dll',
    'swscale-*.dll',
    # bz2 is a transitive ffmpeg/avformat dep on Windows builds.
    'bz2.dll',
    # gstjpeg (jpegenc/jpegdec) → libjpeg-turbo on Windows MSVC build. Upstream
    # has no `lib` prefix and no dash (`jpeg8.dll`); pattern `jpeg*.dll` also
    # covers future soversion bumps.
    'jpeg*.dll',
    # gstpango (clockoverlay, textoverlay, timeoverlay) → Pango/Cairo text-rendering
    # stack. clockoverlay is used by the test-mode video source to burn the source-
    # side wall clock into each frame, so integration tests can correlate audio
    # bursts with video frames (see plans/keen-puzzling-hollerith.md §B). Phase 1b
    # capture pipelines never used overlay elements, so these libs are NEW additions
    # to the bundle whitelist. 1.29.x ships cairo.dll — wildcards cover it plus
    # any future soversion bump. harfbuzz/freetype/fribidi/libpng16/pixman are all standard transitive
    # deps of Pango/Cairo on Windows. fontconfig is optional in some builds but
    # gst-plugins-base/ext/pango links it on MSVC, so it's required here too.
    'pango-1.0-*.dll',
    'pangocairo-1.0-*.dll',
    'pangowin32-1.0-*.dll',
    # pangoft2 — Pango's FreeType backend. gstpango.dll's underlying text renderer
    # goes through PangoFt2 for native Windows font rasterization; without this
    # library Pango can't open any font and gstpango fails to LoadLibrary at plugin
    # registration. Diagnosed 2026-05-19 via gst-inspect on the bundled runtime:
    # "Failed to load plugin gstpango.dll: The specified module could not be found"
    # was caused by missing pangoft2-1.0-0.dll. Adding it (and libcharset-1 below)
    # is what makes clockoverlay actually loadable in the portable mode.
    'pangoft2-1.0-*.dll',
    # libcharset is libiconv's character-set companion. Some installs ship it as
    # a separate DLL alongside libiconv-2.dll; absence makes fontconfig fail its
    # init scan, which propagates back as gstpango unable to find any font.
    'libcharset-*.dll',
    'cairo*.dll',
    # harfbuzz: 1.29 ships `harfbuzz.dll` (no soversion). The `harfbuzz*.dll` pattern
    # also matches `harfbuzz-cairo.dll` / `harfbuzz-gobject.dll` / `harfbuzz-subset.dll`
    # (1.29 split helpers). All three are transitively LoadLibrary'd by pango at runtime —
    # easier to ship the whole family than enumerate which exact set pango opens.
    'harfbuzz*.dll',
    'freetype-*.dll',
    'fribidi-*.dll',
    # libpng: 1.29 ships `png16.dll`. `*png16*.dll` matches it plus any future
    # soversion bump.
    '*png16*.dll',
    'pixman-*.dll',
    'fontconfig-*.dll',
    # expat: 1.29 ships `libexpat.dll` (with `lib` prefix). `*expat*.dll` covers
    # it plus any future naming. Pulled in transitively by fontconfig.
    '*expat*.dll'
)

# GStreamer plugins (runtime/lib/gstreamer-1.0). Each one maps to specific elements
# RizoCast pipelines need; comments name the elements so future maintenance can
# trace plugin → use site without re-reading the prober.
$PluginFiles = @(
    # Core pipeline elements: queue, tee, fakesink, identity, filesrc/filesink,
    # capsfilter - used everywhere, plus app pipeline integration (appsrc/appsink)
    # and caps type discovery (autoload for media negotiation).
    'gstcoreelements.dll',
    'gstapp.dll',
    'gsttypefindfunctions.dll',
    # Probe sources for encoder availability detection (GstEncoderProber).
    'gstvideotestsrc.dll',
    'gstaudiotestsrc.dll',
    # Conversion + parser plumbing for matrix/colour/sample-rate adaptation and
    # post-RTP-depay AU/NALU parsing.
    'gstvideoconvertscale.dll',
    # gstcompositor provides `compositor` — the per-device video grid mixer that
    # composites 1..4 raw pool sources (fed by RawFanout appsrc cells) into one canvas
    # (Phase 10 W10.3 / ADR-0043 §Decision 2). gst-plugins-bad ships it in its own DLL;
    # without it every virtual-device composition pipeline fails element-not-found at
    # mount/open. interleave/deinterleave for the audio-concat lane come from
    # gstinterleave.dll (already whitelisted below — NOT re-added here).
    'gstcompositor.dll',
    # Video rate adapter (drop-only mode used by preview branch to cap encode to 10 fps).
    # Separate from gstvideoconvertscale because gst-plugins-base ships videorate in its
    # own plugin DLL — easy whitelist gap to introduce when adding new pipeline stages.
    'gstvideorate.dll',
    'gstaudioconvert.dll',
    'gstaudioresample.dll',
    # gstaudiomixer provides audiomixer (gst-plugins-bad). audiomixmatrix lives in its
    # own separate plugin (gstaudiomixmatrix.dll below); audiointerleave was the
    # original W1b2 matrix element but the implementation moved to audiomixmatrix in
    # PR1 (see ADR-0009 §Implementation). gstaudiomixer.dll still bundled because
    # audiomixer / audiointerleave remain useful for future receiver-side mixing.
    'gstaudiomixer.dll',
    # gstaudiomixmatrix provides audiomixmatrix — the static-pad N-in M-out channel
    # matrix mixer used by AudioLayoutMatrix (ADR-0009 cyclic fill). Separate plugin
    # DLL from gstaudiomixer; easy to miss when copying the whitelist from
    # gst-launch-style pipeline strings (the element name is two words, the plugin is
    # one word). See `docs/adr/0009-audio-layout-enum-with-cyclic-fill.md` §Implementation.
    'gstaudiomixmatrix.dll',
    # gstinter provides intervideosink/intervideosrc + interaudiosink/interaudiosrc —
    # the inter-element pair that bridges a producer pipeline (owns hardware capture)
    # to N independent consumer pipelines (preview, RTSP). Replaces W1b2's single-
    # pipeline + tee + valves design which deadlocked on valve event-drop + GstAggregator
    # zero-pad semantics. See ADR-0015 (`docs/adr/0015-branch-gating-via-inter-elements.md`)
    # and the related Phase 1b blockers log entry in master-tracker.md.
    'gstinter.dll',
    # gstinterleave provides deinterleave + interleave (gst-plugins-good). deinterleave
    # splits the raw PCM stream into N mono pads at the input of the AudioLayout matrix.
    'gstinterleave.dll',
    # gstdebug provides capssetter — the device composition's positioned-relabel stage
    # between the unpositioned (channel-mask=0x0) concatenated track and the encoder
    # (W10.9 I1: avenc_aac refuses to initialize without a defined channel layout, and
    # audioconvert cannot relabel unpositioned→positioned without a mix-matrix). Pure
    # caps rewrite, no sample mutation. See DeviceLaunchBuilder.EncoderInputCaps.
    'gstdebug.dll',
    'gstvideoparsersbad.dll',
    'gstaudioparsers.dll',
    'gstvideofilter.dll',
    'gstplayback.dll',
    # Windows capture: MediaFoundation provides mfvideosrc and mf* encoders;
    # WASAPI2 provides audio source enumeration (legacy gstwasapi kept only
    # because some Phase 1a probe paths still reference its element factories —
    # capture itself goes through wasapi2). Non-MediaFoundation video capture
    # is handled by gstdirectshow.dll (dshowvideosrc + dshowdeviceprovider);
    # the dshow provider doesn't publish device.api on enumerated GstDevices,
    # so GstDeviceEnumerator synthesises `directshow` as the kind for any
    # Video/Source without device.api. ksvideosrc / gstwinks.dll (Kernel
    # Streaming) is *intentionally excluded* — operator decision 2026-05-14:
    # legacy driver, duplicates dshow coverage, KS-only devices not on RizoCast's
    # target hardware list. Do NOT add gstwinks.dll back here even though it
    # exists in the dev install. directsoundsrc is legacy audio capture kept
    # for parity with the dev install; d3d11 is needed for screen-capture
    # sources and zero-copy paths used by nvcodec. As of Phase 9 (ADR-0040)
    # gstd3d11.dll is LOAD-BEARING, not an optional nvcodec/zero-copy helper:
    # the desktop / screen-capture source uses d3d11screencapturesrc, which
    # ships in this DLL. A future cleanup pass MUST NOT drop it. gstd3d12.dll
    # is omitted by
    # choice — RizoCast pipelines don't use D3D12 paths (see the matching
    # comment in $RuntimeBinFiles).
    'gstmediafoundation.dll',
    'gstwasapi.dll',
    'gstwasapi2.dll',              # also serves Phase 9 desktop-audio loopback (ADR-0041) — same plugin, no new DLL
    'gstdirectsoundsrc.dll',
    'gstdirectshow.dll',
    'gstd3d11.dll',                # d3d11screencapturesrc — Phase 9 desktop capture (ADR-0040); do NOT remove
    # Blackmagic DeckLink capture (decklinkvideosrc + decklinkaudiosrc + the
    # decklinkdeviceprovider). Without this the operator cannot pick the SDI
    # input directly; MediaFoundation also exposes the same card under a
    # different name, but that path goes through the WDM shim and loses some
    # capture modes (10-bit / HDYC). Plugin needs the system-wide Blackmagic
    # Desktop Video driver — bundling the DLL alone is enough on machines that
    # already have the driver installed (the standard prereq for SDI capture).
    'gstdecklink.dll',
    # ASIO audio capture (asiosrc + asiodeviceprovider) — NOT bundled with
    # upstream GStreamer MSVC due to Steinberg SDK licensing constraints
    # on the prebuilt installer. Pro-audio device coverage on the bundled
    # build is therefore limited to WASAPI2; M-Audio / RME / MOTU / Focusrite
    # devices surfaced only via ASIO won't appear in Phase 1a discovery on
    # rigs running the portable bundle. Operators who need ASIO must either
    # source `gstasio.dll` separately (built against the matching ABI) or install
    # system GStreamer and run in operator-provisioned mode.
    # Encoders (CodecMapBuilder canonical order). qsv covers qsvh264enc +
    # qsvav1enc when available; mediafoundation already covers mfh264enc;
    # rav1e + x264 are software fallbacks (rav1e = bundled SW AV1 encoder per
    # ADR-0014, replacing SVT-AV1 which isn't in the upstream MSVC
    # bundle); libav provides avenc_aac.
    #
    # gstnvcodec.dll is NOT in this static list — it is bundled CONDITIONALLY in the
    # GStreamer-copy step below, only when a CUDA-12 redist dir is provided ($bundleNvenc).
    # ADR-0049 superseded the 2026-05-17 unconditional exclusion: shipping ABI-matched
    # CUDA-12 redist (nvrtc/nvjpeg) in runtime/bin lets GstRuntime's PATH-prepend shadow the
    # operator's CUDA, killing the cross-ABI heap corruption at the root. Probing it is
    # crash-isolated regardless (ADR-0048).
    'gstqsv.dll',
    # gstamfcodec — AMD AMF hardware encoders (amfh264enc / amfav1enc; ADR-0067). Unlike NVENC
    # (gstnvcodec needs a bundled CUDA-12 redist, ADR-0049), AMF's runtime amfrt64.dll ships with
    # the operator's Adrenalin GPU driver — so NO redist is bundled, just the plugin DLL. On non-AMD
    # machines the plugin loads but registers zero elements (warns "amfrt64.dll not found"), which
    # the prober reports as hardware_unsupported — harmless to bundle unconditionally.
    'gstamfcodec.dll',
    'gstrav1e.dll',
    # dav1ddec — AV1 decoder for IP-camera decode mode (Phase 8, ADR-0039)
    'gstdav1d.dll',
    'gstx264.dll',
    'gstopus.dll',
    # opusparse lives in its own plugin DLL (separate from gstopus which has the
    # encoder); needed by post-RTP-depay AU normalisation in Receiver.
    'gstopusparse.dll',
    'gstlibav.dll',
    # gstfdkaac.dll (Fraunhofer FDK AAC encoder) is INTENTIONALLY NOT in this static
    # list — the upstream GStreamer MSVC bundle on Windows usually does NOT ship the
    # FDK linkage because of build-time license sensitivities, so a literal entry here
    # would make publish-source.ps1 throw on every machine that lacks it. Instead it is
    # bundled OPPORTUNISTICALLY in the GStreamer-copy step below: copied (together with
    # its fdk-aac-2.dll codec dependency) when present in the GStreamer install, silently
    # skipped when absent — never fatal. Source code (EncoderLaunchBuilder,
    # CodecMapBuilder, GstEncoderProber) supports fdkaacenc as an opt-in AAC encoder; when
    # the pair lands in the bundle the codec-map UI surfaces it. Recommended for 4-channel
    # AAC because it emits channel_configuration=0 + a Program Config Element matching the
    # source channel-mask, where avenc_aac hard-codes channel_configuration=4 (MPEG 4.0
    # surround) that Chrome's AAC decoder refuses. See project memory
    # [[project_aac_4ch_chrome_unplayable]]. Build recipe for the plugin (it is not in
    # stock installs): `meson compile -C builddir gstfdkaac` in the gstreamer-sharp
    # monorepo, then deploy gstfdkaac.dll + fdk-aac-2.dll into the GStreamer install.
    # RTP payloaders: rtph264pay/depay, rtpopuspay/depay, rtpmp4apay/depay live in
    # gstrtp. AV1 payloaders are in the Rust-based gstrsrtp plugin (separate DLL).
    'gstrtp.dll',
    'gstrsrtp.dll',
    'gstrtpmanager.dll',
    # RTSP source (Receiver) + client sink (out-of-band push, optional).
    'gstrtsp.dll',
    'gstrtspclientsink.dll',
    # Muxers + DASH packaging for LL-DASH output and recording. In 1.29.x:
    #   - gstisomp4.dll (LGPL, gst-plugins-good) = mp4mux + qtmux + 3gppmux +
    #     qtdemux + ismlmux + mj2mux + qtmoovrecover + rtpxqtdepay. Non-fragmented
    #     MP4/QT family — what classic recording uses.
    #   - gstisobmff.dll (MPL, gst-plugins-rs) = cmafmux + dashmp4mux + isofmp4mux
    #     + isomp4mux + onviffmp4mux + onvifmp4mux. The Rust-based CMAF /
    #     fragmented-MP4 muxers. dashmp4mux is the LL-DASH writer hosted by
    #     dashsink2 in Phase 2. In 1.29.x this DLL also hosts isomp4mux + the
    #     second onvif variant.
    'gstisomp4.dll',
    'gstisobmff.dll',
    'gstmatroska.dll',
    'gstdash.dll',
    'gstmpegtsmux.dll',
    # Audio analysis for preview/levels tab.
    'gstlevel.dll',
    # jpegenc — preview branch's appsink-feeding encoder (W1b2/P4). Lives in its
    # own DLL (gst-plugins-good); easy to forget when adding the preview branch.
    'gstjpeg.dll',
    # gstpango provides clockoverlay + timeoverlay + textoverlay. The test-mode
    # video source (CaptureSourceFactory.BuildTestModeVideoSource) chains
    # videotestsrc → clockoverlay so each test-mode frame carries a burned-in
    # ISO-8601 wall-clock timestamp; integration tests correlate this with audio
    # bursts to measure A/V drift end-to-end. Plugin needs the Pango/Cairo
    # native libs added to $PluginLibFiles above; missing those = plugin DLL
    # fails to LoadLibrary when clockoverlay is first used at runtime.
    'gstpango.dll',
    # Core tracers (latency / leaks / log / rusage / stats) — opt-in via GST_TRACERS
    # env var. Bundled because operator-side leak debugging is a recurring need (e.g.
    # the 2026-05-16 preview AppSink investigation) and the DLL is tiny (~85 KB).
    # Tracers stay dormant unless GST_TRACERS is set, so cost is zero at runtime.
    'gstcoretracers.dll'
)

# CUDA-12 redistributable DLLs for portable NVENC (ADR-0049). Unlike every list above,
# these are sourced from $CudaRedistDir (operator-provisioned CUDA-12.x redist), NOT from
# $gstRoot — they are not part of the GStreamer install. Shipped into runtime/bin so
# GstRuntime's PATH-prepend makes gstcuda/gstnvcodec's dynamic name-based LoadLibrary
# resolve OUR ABI-matched CUDA-12 ahead of the operator's (possibly CUDA-13) install,
# killing the cross-ABI heap corruption at its root rather than masking it. Driver DLLs
# (nvcuda/nvEncodeAPI64/nvcuvid) are NOT here — they ship with the GPU driver and stay
# operator-provisioned. cudart64_* is deliberately absent: gstcuda uses the CUDA Driver
# API (nvcuda.dll), not the runtime API (verified by PE-import inspection, ADR-0049 C2).
$CudaRedistFiles = @(
    'nvrtc64_120_0.dll',
    'nvrtc-builtins64_12*.dll',   # minor varies; must pair with nvrtc64_120_0 from the same redist version
    'nvjpeg64_12.dll'
)
# nvJitLink is an nvrtc-12.4+ dependency; older CUDA-12 minors don't ship/need it. Copy if
# present, never fail-fast on absence (unlike $CudaRedistFiles which are mandatory).
$CudaRedistOptionalFiles = @('nvJitLink_120_0.dll')

# -------------------- Helpers ------------------------------------------------------

function Write-Step([string]$msg) {
    Write-Host ""
    Write-Host "==> $msg" -ForegroundColor Cyan
}

function Resolve-GStreamerRoot {
    if ($GStreamerRoot) { return $GStreamerRoot }
    if ($env:GSTREAMER_1_0_ROOT_MSVC_X86_64) { return $env:GSTREAMER_1_0_ROOT_MSVC_X86_64 }
    return 'C:\Program Files\gstreamer\1.0\msvc_x86_64'
}

function Resolve-CudaRedistDir {
    # Mirrors Resolve-GStreamerRoot: explicit -CudaRedistDir wins, then the
    # CUDA12_REDIST_DIR env var, else the in-house provisioned default. Per ADR-0049
    # the operator decision is copy-from-provisioned-path: the redist is neither
    # committed nor downloaded. Operator decision 2026-06-02 makes NVENC the default —
    # hardware encoders always publish from $DefaultCudaRedistDir unless the operator
    # explicitly opts out by binding -CudaRedistDir '' (empty), which returns $null
    # ("no NVENC bundling") for a software-only bundle.
    # $CudaRedistDirExplicit (captured at script scope) distinguishes "passed empty to opt
    # out" from "not passed": an unbound [string] param and an explicit '' are otherwise
    # indistinguishable here.
    if ($CudaRedistDirExplicit) {
        if ($CudaRedistDir) { return $CudaRedistDir }
        return $null  # explicit empty → opt out of NVENC bundling
    }
    if ($env:CUDA12_REDIST_DIR) { return $env:CUDA12_REDIST_DIR }
    return $DefaultCudaRedistDir
}

function Copy-WhitelistFiles {
    param(
        [string]$SourceDir,
        [string]$DestDir,
        [string[]]$Patterns,
        [string]$Category
    )
    $copied = 0
    $missing = @()
    foreach ($pattern in $Patterns) {
        # Resolve the pattern against SourceDir. Patterns may be literal names or
        # wildcards; Get-ChildItem handles both. Missing literal names are reported
        # so the operator can see what's drifted between GStreamer versions.
        $matches = @(Get-ChildItem -Path (Join-Path $SourceDir $pattern) -ErrorAction SilentlyContinue -File)
        if ($matches.Count -eq 0) {
            $missing += $pattern
            continue
        }
        foreach ($f in $matches) {
            Copy-Item -LiteralPath $f.FullName -Destination $DestDir -Force
            $copied++
        }
    }
    Write-Host ("  {0}: copied {1} file(s)" -f $Category, $copied)
    if ($missing.Count -gt 0) {
        Write-Host ("  {0}: MISSING from GStreamer install - {1}" -f $Category, ($missing -join ', ')) -ForegroundColor Yellow
        # Missing literal (non-wildcard) entries are fatal: they signal the
        # whitelist is out of date relative to the upstream MSI. Wildcards that
        # match zero files also count - they exist because we expect the family
        # (libffi-X.dll) to be present in some version.
        throw "Whitelist entries not found in $SourceDir : $($missing -join ', ')"
    }
}

# -------------------- 1. Verify prereqs --------------------------------------------

Write-Step "Verify prereqs"

$dotnetVersion = (& dotnet --version) 2>$null
if (-not $dotnetVersion -or [version]($dotnetVersion.Split('-')[0]) -lt [version]'10.0.0') {
    throw "dotnet SDK 10.0+ required. Found: '$dotnetVersion'. Install from https://dotnet.microsoft.com/."
}
Write-Host "  dotnet: $dotnetVersion"

if (-not $SkipFrontend) {
    $nodeVersion = (& node --version) 2>$null
    if (-not $nodeVersion) { throw "node not found on PATH; SourceAdminClient build requires Node.js." }
    Write-Host "  node: $nodeVersion"
}

$gstRoot = Resolve-GStreamerRoot
if (-not (Test-Path (Join-Path $gstRoot 'bin\gstreamer-1.0-0.dll'))) {
    throw "GStreamer install not found at '$gstRoot'. Set GSTREAMER_1_0_ROOT_MSVC_X86_64 or pass -GStreamerRoot."
}
$gstVersion = (& (Join-Path $gstRoot 'bin\gst-inspect-1.0.exe') --version | Select-Object -First 1)
Write-Host "  GStreamer: $gstRoot ($gstVersion)"

# No coarse version gate: the in-repo gstreamer-sharp fork is built against
# 1.29.x (ADR-0022), which is the supported runtime line. The full version
# string still flows into runtime/LICENSES/README.txt below as a
# traceability stamp. If a future preview reintroduces a broken plugin, it
# surfaces when the host first loads that plugin at runtime (manual gate step)
# rather than via a coarse version gate here.
if (-not [regex]::IsMatch($gstVersion, 'gst-inspect-1\.0\s+version\s+\d+\.\d+\.\d+')) {
    throw "Could not parse GStreamer version from '$gstVersion'. Expected 'gst-inspect-1.0 version X.Y.Z'."
}

# NVENC bundling decision (ADR-0049). $bundleNvenc / $cudaRedistDir are script-scoped so the
# GStreamer-copy step (4) and LICENSES step (5) can read them. Three states:
#   1. Redist dir set but invalid (missing dir OR missing the mandatory nvrtc64_120_0.dll)
#      → throw: the operator explicitly asked for NVENC but pointed us at the wrong place.
#      Catching this here (not at Copy-WhitelistFiles) gives a redist-specific error.
#   2. Redist dir unset/empty → $bundleNvenc = $false: skip gstnvcodec + CUDA redist entirely
#      so a non-NVIDIA publish needs no provisioning. nvh264enc/nvav1enc are simply absent.
#   3. Valid → $bundleNvenc = $true: gstnvcodec + the ABI-matched CUDA-12 redist get bundled.
$script:cudaRedistDir = Resolve-CudaRedistDir
$script:bundleNvenc = $false
if ($cudaRedistDir) {
    # nvrtc64_120_0.dll is the literal NVRTC name gstcuda loads (ADR-0049) and is present in
    # every CUDA-12.x redist — use it as the sentinel that the dir is a real CUDA-12 redist.
    if (-not (Test-Path (Join-Path $cudaRedistDir 'nvrtc64_120_0.dll'))) {
        throw "CUDA-12 redist dir '$cudaRedistDir' is invalid for NVENC bundling (ADR-0049): directory missing or does not contain nvrtc64_120_0.dll. Point -CudaRedistDir / CUDA12_REDIST_DIR at a CUDA-12.x redistributable bin folder, or unset it to publish without NVENC."
    }
    $script:bundleNvenc = $true
    Write-Host "  NVENC: bundling from CUDA-12 redist $cudaRedistDir (gstnvcodec re-enabled, ADR-0049)" -ForegroundColor Green
} else {
    Write-Host "  NVENC: not bundled (CUDA12_REDIST_DIR not set) - nvh264enc/nvav1enc unavailable in this bundle" -ForegroundColor Yellow
}

# -------------------- 2. Build frontend --------------------------------------------

if (-not $SkipFrontend) {
    Write-Step "Build SourceAdminClient (Vite → src/Source.Host/wwwroot/admin)"
    Push-Location 'clients\SourceAdminClient'
    try {
        # `npm install` (not `npm ci`) because the latter wipes node_modules before
        # reinstalling, which fails with EPERM when build\dev.cmd has the Vite dev
        # server running (rolldown native binding is locked). `npm install` is
        # idempotent: if package-lock.json is satisfied, nothing changes; otherwise
        # it patches in the deltas. Tradeoff: we trade strict lockfile fidelity for
        # the ability to publish while dev is live. The lockfile is still consulted
        # to pin versions on a clean checkout.
        & npm install
        if ($LASTEXITCODE -ne 0) { throw "npm install failed (exit $LASTEXITCODE)" }
        & npm run build
        if ($LASTEXITCODE -ne 0) { throw "npm run build failed (exit $LASTEXITCODE)" }
    } finally {
        Pop-Location
    }
} else {
    Write-Step "Skip frontend build (-SkipFrontend)"
}

# -------------------- 2b. Guard: Source.Host must not be running ------------------
# Frontend rebuild (step 2) always completes first so the latest UI assets are
# current on disk. The heavy publish steps — dotnet publish, GStreamer copy —
# require the output directory to be writable, which they cannot be
# if Source.Host.exe is running from publish/source and holding a lock on its
# own files. Fail here with a clear message rather than letting Remove-Item
# raise an obscure access-denied mid-publish.

Write-Step "Check: Source.Host running state"
$runningHost = Get-Process -Name 'Source.Host' -ErrorAction SilentlyContinue
if ($runningHost) {
    # Host is live: full dotnet publish would fail (EXE locked). Instead, hot-swap
    # only the static frontend assets — ASP.NET Core's static-file middleware serves
    # them directly from disk, so no restart is needed for a UI-only update.
    $pids = ($runningHost | ForEach-Object { $_.Id }) -join ', '
    Write-Host "  Source.Host is running (PID $pids) — hot-swapping frontend assets only" -ForegroundColor Yellow

    if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'publish\source' }
    $publishWwwroot = Join-Path $OutputDir 'wwwroot\admin'
    if (Test-Path $publishWwwroot) {
        $srcWwwroot = Join-Path $RepoRoot 'src\Source.Host\wwwroot\admin'
        # Clear the assets/ folder first so old content-hashed bundles don't
        # accumulate (Vite emits NEW hashes each build; the old ones are dead
        # weight and confuse cache diagnostics). index.html is overwritten by
        # the copy below, so we don't need to delete it separately.
        $publishAssets = Join-Path $publishWwwroot 'assets'
        if (Test-Path $publishAssets) {
            Remove-Item -Path (Join-Path $publishAssets '*') -Force -ErrorAction SilentlyContinue
        }
        Copy-Item -Path (Join-Path $srcWwwroot '*') -Destination $publishWwwroot -Recurse -Force
        Write-Host "  Copied: $srcWwwroot → $publishWwwroot" -ForegroundColor Green
        Write-Host "  Full publish skipped (host is live). Restart Source.Host for binary/plugin changes."
    } else {
        Write-Host "  Publish dir not found at $publishWwwroot — run a full publish first with Source.Host stopped." -ForegroundColor Yellow
    }
    exit 0
}
Write-Host "  Source.Host: not running — proceeding with full publish"

# -------------------- 3. dotnet publish (framework-dependent win-x64) --------------

if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'publish\source' }
Write-Step "Publish Source.Host → $OutputDir"

if (Test-Path $OutputDir) {
    # Wipe before publish so stale files from a prior run (renamed assemblies,
    # removed plugins) don't linger. Safer than `dotnet publish` -p:CleanOutput.
    Remove-Item -Recurse -Force $OutputDir
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

# Flags rationale lives in src/Source.Host/Source.Host.csproj. Summary:
#   -r win-x64           → ADR-0013 win-x64-only scope
#   --self-contained false → .NET 10 is operator-provisioned (saves ~70 MB)
#   /p:PublishSingleFile=false → native runtime/ must be filesystem-adjacent to EXE
& dotnet publish 'src\Source.Host\Source.Host.csproj' `
    --configuration Release `
    --runtime win-x64 `
    --self-contained false `
    /p:PublishSingleFile=false `
    --output $OutputDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }

# Strip debug symbols from the portable bundle. *.pdb (Source.Host + every project ref) are
# dev-only debug symbols — dead weight in a redistributable bundle. Deleted post-publish
# rather than via /p:DebugType=None so `dotnet build` / `dotnet run` keep their symbols for
# local debugging; only the published artifact is stripped.
$pdbs = @(Get-ChildItem -Path $OutputDir -Recurse -Filter '*.pdb' -File -ErrorAction SilentlyContinue)
foreach ($pdb in $pdbs) { Remove-Item -LiteralPath $pdb.FullName -Force }
Write-Host "  symbols: stripped $($pdbs.Count) *.pdb file(s) from bundle"

# -------------------- 3b. Verify OpenCvSharp natives + face-blur models (ADR-0035) --
# The optional best-effort face-blur confidentiality mode (ADR-0035) needs:
#   - OpenCvSharpExtern.dll       (P/Invoke surface; shipped by OpenCvSharp4.runtime.win,
#                                  flattened into the publish root by `-r win-x64`)
#   - models/face_detection_yunet_2023mar.onnx  (YuNet default detector, OpenCV Zoo, MIT)
#   - models/haarcascade_frontalface_default.xml (Haar fallback, OpenCV data, Apache-2.0)
# `dotnet publish -r win-x64` should already place the native (RID asset) and the models
# (CopyToOutputDirectory Content propagated transitively from RizoCast.MediaCore.Source).
# Verify fail-fast in the same spirit as Copy-WhitelistFiles (ADR-0034 keeps the hard gate
# at copy level): a missing native means face blur would crash at producer open; a missing
# model means pipeline_build_failed on the target. The native is not recoverable here, so it
# throws; the models are committed in-repo, so we restore them if the project-ref propagation
# ever regresses rather than shipping a broken bundle.
Write-Step "Verify OpenCvSharp natives + face-blur models (ADR-0035)"

$opencvExtern = Join-Path $OutputDir 'OpenCvSharpExtern.dll'
if (-not (Test-Path $opencvExtern)) {
    throw "OpenCvSharpExtern.dll missing from $OutputDir after publish — face blur (ADR-0035) would crash at producer open. Expected the OpenCvSharp4.runtime.win RID-native to flatten into the publish root via -r win-x64."
}
Write-Host "  opencv: OpenCvSharpExtern.dll present"

$modelsDst = Join-Path $OutputDir 'models'
$modelsSrc = Join-Path $RepoRoot 'src\RizoCast.MediaCore.Source\models'
New-Item -ItemType Directory -Force -Path $modelsDst | Out-Null
foreach ($m in @('face_detection_yunet_2023mar.onnx', 'haarcascade_frontalface_default.xml')) {
    $dst = Join-Path $modelsDst $m
    if (Test-Path $dst) {
        Write-Host "  models: $m present"
    } else {
        $src = Join-Path $modelsSrc $m
        if (-not (Test-Path $src)) {
            throw "Face-blur model '$m' missing from both the publish output and $modelsSrc — cannot assemble a runnable bundle (ADR-0035)."
        }
        Copy-Item -LiteralPath $src -Destination $dst -Force
        Write-Host "  models: $m — project-ref propagation missing, restored from source" -ForegroundColor Yellow
    }
}

# -------------------- 4. Copy curated GStreamer runtime ----------------------------

Write-Step "Copy GStreamer runtime (curated whitelist)"

$runtimeBin = Join-Path $OutputDir 'runtime\bin'
$runtimePlugins = Join-Path $OutputDir 'runtime\lib\gstreamer-1.0'
New-Item -ItemType Directory -Force -Path $runtimeBin | Out-Null
New-Item -ItemType Directory -Force -Path $runtimePlugins | Out-Null

$srcBin = Join-Path $gstRoot 'bin'
$srcPlugins = Join-Path $gstRoot 'lib\gstreamer-1.0'

Copy-WhitelistFiles -SourceDir $srcBin -DestDir $runtimeBin -Patterns $RuntimeBinFiles -Category 'core libs'
Copy-WhitelistFiles -SourceDir $srcBin -DestDir $runtimeBin -Patterns $SupportLibFiles -Category 'support libs'
Copy-WhitelistFiles -SourceDir $srcBin -DestDir $runtimeBin -Patterns $PluginLibFiles -Category 'plugin-specific libs'
Copy-WhitelistFiles -SourceDir $srcPlugins -DestDir $runtimePlugins -Patterns $PluginFiles -Category 'plugins'

# NVENC (gstnvcodec) is bundled only when the operator provisioned a CUDA-12 redist dir
# (ADR-0049). The plugin DLL comes from the GStreamer install; the CUDA-12 redist DLLs come
# from $cudaRedistDir and shadow the operator's CUDA via runtime/bin PATH-prepend.
if ($bundleNvenc) {
    Copy-WhitelistFiles -SourceDir $srcPlugins -DestDir $runtimePlugins -Patterns @('gstnvcodec.dll') -Category 'nvcodec plugin'
    Copy-WhitelistFiles -SourceDir $cudaRedistDir -DestDir $runtimeBin -Patterns $CudaRedistFiles -Category 'CUDA-12 redist (required)'
    # Optional CUDA redist DLLs: copy if present, never fail on absence (nvJitLink is
    # nvrtc-12.4+ only). Mirror Copy-WhitelistFiles' copy mechanics without the throw.
    foreach ($pattern in $CudaRedistOptionalFiles) {
        $opt = @(Get-ChildItem -Path (Join-Path $cudaRedistDir $pattern) -ErrorAction SilentlyContinue -File)
        foreach ($f in $opt) { Copy-Item -LiteralPath $f.FullName -Destination $runtimeBin -Force }
        if ($opt.Count -gt 0) { Write-Host ("  CUDA-12 redist (optional): copied {0}" -f ($opt.Name -join ', ')) }
        else { Write-Host ("  CUDA-12 redist (optional): {0} not present (ok - nvrtc-12.4+ only)" -f $pattern) }
    }
} else {
    Write-Host "  NVENC: skipped (no CUDA-12 redist dir) - gstnvcodec + CUDA redist not bundled" -ForegroundColor Yellow
}

# FDK AAC (fdkaacenc) is bundled OPPORTUNISTICALLY — copied when present in the GStreamer
# install, silently skipped when absent (never fatal). It is deliberately NOT in the
# throwing $PluginFiles whitelist because stock upstream MSVC installs omit it for license
# reasons (see the matching comment in $PluginFiles). When this build's GStreamer install
# carries a locally-built gstfdkaac.dll, both it and its fdk-aac-2.dll codec dependency are
# bundled so the portable runtime exposes fdkaacenc (preferred for Chrome-decodable
# 4-channel AAC). The two DLLs MUST travel together: the plugin links its codec library by
# SONAME fdk-aac-2.dll (note the -2 suffix) and fails LoadLibrary at plugin registration
# without it, so bundling the plugin alone would be worse than not bundling it at all.
$fdkPlugin = @(Get-ChildItem -Path (Join-Path $srcPlugins 'gstfdkaac.dll') -ErrorAction SilentlyContinue -File)
if ($fdkPlugin.Count -gt 0) {
    $fdkLib = @(Get-ChildItem -Path (Join-Path $srcBin 'fdk-aac-2.dll') -ErrorAction SilentlyContinue -File)
    if ($fdkLib.Count -gt 0) {
        # Codec lib confirmed present — bundle the pair (plugin → plugins dir, lib → bin).
        Copy-Item -LiteralPath $fdkPlugin[0].FullName -Destination $runtimePlugins -Force
        Copy-Item -LiteralPath $fdkLib[0].FullName -Destination $runtimeBin -Force
        Write-Host "  FDK AAC: bundled gstfdkaac.dll + fdk-aac-2.dll (fdkaacenc available)" -ForegroundColor Green
    } else {
        # Plugin present but its codec lib is not — bundling the plugin alone would crash at
        # registration. Skip the pair entirely to keep the runtime self-consistent.
        Write-Host "  FDK AAC: gstfdkaac.dll found but fdk-aac-2.dll missing from bin - skipped (plugin would fail to load)" -ForegroundColor Yellow
    }
} else {
    Write-Host "  FDK AAC: gstfdkaac.dll not in GStreamer install - skipped (build it from the monorepo to enable fdkaacenc)" -ForegroundColor Yellow
}

# gst-inspect-1.0.exe ships for operator diagnostics on the target machine
# ("which plugins loaded?", "why is element X missing?"). It links to the same
# gstreamer-1.0-0.dll we just copied; no extra deps.
Copy-Item -LiteralPath (Join-Path $srcBin 'gst-inspect-1.0.exe') -Destination $runtimeBin -Force

# gst-device-monitor-1.0.exe answers the question gst-inspect cannot: "what does
# GstDeviceMonitor actually enumerate on this target machine, before any RizoCast
# filtering kicks in?". Required for diagnosing capture-endpoint visibility on
# operator machines that have system audio/video providers but RizoCast still
# shows them missing — e.g. wasapi2 returning zero capture endpoints when the
# OS-level mmsys.cpl Recording tab is populated (typical cause: per-app
# microphone privacy block, IMMDevice default-endpoint misconfig, or the legacy
# wasapi/directsound providers being the only path the OS exposes). Without this
# tool in the bundle, that diagnosis requires copying the exe from a dev install
# every time — which already burned us once on a test-machine triage. Same
# DLL deps as gst-inspect, no extra copies needed.
Copy-Item -LiteralPath (Join-Path $srcBin 'gst-device-monitor-1.0.exe') -Destination $runtimeBin -Force

# Fontconfig config tree (etc/fonts) is required by pango for text rendering used
# by the test-mode video source's clockoverlay/textoverlay watermark. Without these
# config files pango finds no fonts and renders empty frames — symptom 2026-05-19
# was BMPs with no visible watermark text. GstRuntime.ConfigureFontConfigPath probes
# for `runtime/etc/fonts` next to the host binary in portable mode; that's the
# directory tree we populate here. Recursive copy because etc/fonts/conf.d has
# ~20 individual .conf files plus the top-level fonts.conf.
$srcEtcFonts = Join-Path $gstRoot 'etc\fonts'
$dstEtcFonts = Join-Path $OutputDir 'runtime\etc\fonts'
if (Test-Path $srcEtcFonts) {
    New-Item -ItemType Directory -Force -Path $dstEtcFonts | Out-Null
    Copy-Item -Path (Join-Path $srcEtcFonts '*') -Destination $dstEtcFonts -Recurse -Force
    $fontConfFiles = (Get-ChildItem $dstEtcFonts -Recurse -File).Count
    Write-Host "  fontconfig: copied $fontConfFiles file(s) under etc/fonts"
} else {
    Write-Host "  fontconfig: WARN — $srcEtcFonts not found, text-overlay watermarks will render empty in portable mode" -ForegroundColor Yellow
}

# GIO TLS backend (Phase 7 / RTSPS / HTTPS-cert loading, ADR-0037). The bin-level
# OpenSSL DLLs (libssl-*/libcrypto-*) are already in $SupportLibFiles, but GIO's TLS
# implementation lives in a SEPARATE loadable module — lib/gio/modules/gioopenssl.dll
# — that GIO discovers at runtime. Without it the relocated bundle's GIO has NO TLS
# backend, so g_tls_certificate_new_from_pem (Source HTTPS/RTSPS cert load) and
# rtspsrc's rtsps:// TLS would fail even though every bin DLL is present.
#
# Placement: GIO on Windows auto-discovers modules at <dir-of-gio-2.0-0.dll>/../lib/gio/modules,
# i.e. runtime/bin/../lib/gio/modules == runtime/lib/gio/modules. Dropping the module
# there is sufficient — NO env var (GIO_MODULE_DIR / GIO_EXTRA_MODULES) is needed. This
# auto-discovery-relative-to-gio-2.0-0.dll assumption is exactly what the bundle TLS
# host-smoke at the Phase 7 gate confirms (double-click + operator cert → HTTPS+RTSPS).
#
# MUST-tier fail-fast, mirroring Copy-WhitelistFiles' hard gate: a missing module on a
# Phase-7 bundle means TLS silently has no backend on the target, which is worse than a
# loud publish-time failure. (gstreamer-sharp fork ships gio-2.0-0.dll; gio-2.0-0.dll is
# in $SupportLibFiles above so the bin half of the GIO TLS stack is guaranteed copied.)
$srcGioModule = Join-Path $gstRoot 'lib\gio\modules\gioopenssl.dll'
$dstGioModules = Join-Path $OutputDir 'runtime\lib\gio\modules'
if (-not (Test-Path $srcGioModule)) {
    throw "GIO TLS backend module not found at '$srcGioModule'. Required for Phase 7 RTSPS / HTTPS cert loading (ADR-0037) — the bundle's GIO would have no TLS backend without it. This GStreamer install is missing the gioopenssl GIO module."
}
New-Item -ItemType Directory -Force -Path $dstGioModules | Out-Null
Copy-Item -LiteralPath $srcGioModule -Destination $dstGioModules -Force
Write-Host "  gio tls: copied gioopenssl.dll → runtime/lib/gio/modules (GIO TLS backend, ADR-0037)"

# -------------------- 5. LICENSES + run.bat + version stamp ------------------------

Write-Step "Emit LICENSES + run.bat + service bats"

# LICENSES live UNDER runtime/ (next to the third-party DLLs they cover) rather than at
# the bundle root — keeps the root uncluttered while still satisfying LGPL-2.1 / Apache-2.0
# / NVIDIA-EULA redistribution (the notices must travel WITH the binaries; runtime/ is where
# every covered DLL sits). Operator decision 2026-06-22.
$licensesDir = Join-Path $OutputDir 'runtime\LICENSES'
New-Item -ItemType Directory -Force -Path $licensesDir | Out-Null

# Capture the exact upstream GStreamer version that this bundle was built against.
# LGPL-2.1 requires that recipients be able to relink against a modified GStreamer;
# the version stamp lets them grab the matching sources from gstreamer.freedesktop.org.
$versionInfo = @"
RizoCast Source - portable Windows x64 distribution

Built on: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')
GStreamer source: $gstRoot
GStreamer version: $gstVersion

The GStreamer DLLs in runtime/ are unmodified copies from the upstream MSVC x64
build above. RizoCast ships them under LGPL-2.1; you may replace them with a
custom-built GStreamer of the same major.minor version by overwriting the files
in runtime/bin and runtime/lib/gstreamer-1.0.

Upstream sources for the bundled version are available at:
  https://gstreamer.freedesktop.org/src/

C# bindings (gstreamer-sharp.dll, glib-sharp.dll, gio-sharp.dll) are an in-repo
fork of upstream gstreamer-sharp (https://gitlab.freedesktop.org/gstreamer/gstreamer),
LGPL-2.1, built out-of-tree via meson and committed to <repo>/libs/. ADR-0012
(GstSharpBundle NuGet) is superseded by this arrangement — see the new fork ADR
for rationale.

Face-blur confidentiality mode (ADR-0035): the publish root ships OpenCvSharp.dll
(managed wrapper) plus OpenCvSharpExtern.dll and opencv_videoio_ffmpeg*.dll (native
OpenCV, Apache-2.0), and the models/ folder holds the YuNet ONNX detector (OpenCV
Zoo, MIT) and the Haar cascade fallback (OpenCV data, Apache-2.0). These power the
optional CPU-only best-effort face blur applied before encode. See
LICENSES/OpenCV-Apache-2.0.txt, LICENSES/OpenCvSharp.txt, and LICENSES/YuNet-model-MIT.txt.

Voice privacy mode (ADR-0036): the publish root ships NWaves.dll (pure-managed MIT DSP
library) powering the optional CPU-only McAdams-coefficient voice anonymization applied
before encode. No native DLL — see LICENSES/NWaves-MIT.txt.
"@
Set-Content -Path (Join-Path $licensesDir 'README.txt') -Value $versionInfo -Encoding UTF8

# TLS / certificate provisioning note (Phase 7, ADR-0037). Unconditional: every bundle
# can serve HTTPS/WSS/RTSPS, but certificates are operator-provisioned and never bundled
# (TLS != auth; auth stays disabled). Appended rather than baked into $versionInfo so the
# certificate boundary reads as its own paragraph next to the LGPL/redist notices.
Add-Content -Path (Join-Path $licensesDir 'README.txt') -Value @'

TLS certificates (Phase 7, ADR-0037): TLS certificates are operator-provisioned and NOT
bundled. To serve HTTPS/WSS/RTSPS, place a PFX or PEM under the host content root and set
the `tls` block in `source.config.json` (see contracts.md §tls / ADR-0037). The PFX
password is supplied via the env-var named in `tls.passwordSecretRef` — never store the
raw password in config. RizoCast does not generate, rotate, or ship certificates or a CA.
The bundled `runtime/lib/gio/modules/gioopenssl.dll` provides the GIO TLS backend; OpenSSL
(`libssl`/`libcrypto`) is bundled and covered under LICENSES.
'@ -Encoding UTF8

# NVENC paragraph is conditional: only when this bundle actually ships the CUDA-12 redist
# ($bundleNvenc, ADR-0049). Appended rather than baked into $versionInfo so non-NVIDIA
# publishes don't carry a misleading note about CUDA libraries that aren't present.
if ($bundleNvenc) {
    Add-Content -Path (Join-Path $licensesDir 'README.txt') -Value @'

Hardware NVENC (ADR-0049): runtime/bin additionally ships ABI-matched NVIDIA CUDA 12.x
redistributable libraries (nvrtc64_120_0.dll, nvrtc-builtins64_12*.dll, nvjpeg64_12.dll,
and nvJitLink_120_0.dll when present) so the bundled gstnvcodec plugin (nvh264enc /
nvav1enc) resolves our CUDA ahead of any operator-installed CUDA. The NVIDIA GPU driver
itself (nvcuda.dll / nvEncodeAPI64.dll / nvcuvid.dll) is NOT bundled and must be installed
on the target machine. See LICENSES/NVIDIA-CUDA-redist.txt.
'@ -Encoding UTF8
}

# LGPL-2.1 full text. We embed the canonical text inline rather than fetching it
# from the internet - keeps publish hermetic per the operator's "no downloads" rule.
# Source: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.txt (public license text).
$lgplText = @'
GNU LESSER GENERAL PUBLIC LICENSE
Version 2.1, February 1999

Copyright (C) 1991, 1999 Free Software Foundation, Inc.
51 Franklin Street, Fifth Floor, Boston, MA  02110-1301  USA
Everyone is permitted to copy and distribute verbatim copies
of this license document, but changing it is not allowed.

[This is the first released version of the Lesser GPL.  It also counts
 as the successor of the GNU Library Public License, version 2, hence
 the version number 2.1.]

The full text of the GNU Lesser General Public License version 2.1 is
available at:
  https://www.gnu.org/licenses/old-licenses/lgpl-2.1.txt
  https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html

The GStreamer DLLs distributed in runtime/ and the gstreamer-sharp.dll bindings
in the publish root are covered by this license. Modified or unmodified copies
must retain this notice and the upstream copyright notices in the binaries.
'@
Set-Content -Path (Join-Path $licensesDir 'LGPL-2.1.txt') -Value $lgplText -Encoding UTF8

# Phase 4 face-blur (ADR-0035) third-party notices. Embedded inline (hermetic — no
# downloads, same rule the LGPL block follows). Apache-2.0 components carry a concise
# notice + the canonical license URL (full 11 KB text not duplicated); the MIT model
# carries its full (short) permission text.
$opencvText = @'
OpenCV (Open Source Computer Vision Library)
Licensed under the Apache License, Version 2.0.

The native OpenCV libraries redistributed in this bundle — OpenCvSharpExtern.dll links
against OpenCV 4.x, and opencv_videoio_ffmpeg*.dll — are covered by:

  Copyright (C) 2000-2024, OpenCV team and contributors.

  Licensed under the Apache License, Version 2.0 (the "License"); you may not use these
  files except in compliance with the License. You may obtain a copy of the License at:

      http://www.apache.org/licenses/LICENSE-2.0

  Unless required by applicable law or agreed to in writing, software distributed under
  the License is distributed on an "AS IS" BASIS, WITHOUT WARRANTIES OR CONDITIONS OF
  ANY KIND, either express or implied. See the License for the specific language
  governing permissions and limitations under the License.

The Haar cascade model (models/haarcascade_frontalface_default.xml) ships with OpenCV
under this same Apache-2.0 license and retains its original Intel Corporation copyright
header inside the XML. Used by RizoCast Source for the optional best-effort face-blur
confidentiality mode (ADR-0035): CPU-only face detection + blur before encode.
'@
Set-Content -Path (Join-Path $licensesDir 'OpenCV-Apache-2.0.txt') -Value $opencvText -Encoding UTF8

$opencvSharpText = @'
OpenCvSharp — .NET wrapper for OpenCV (https://github.com/shimat/opencvsharp)
Licensed under the Apache License, Version 2.0.

  Copyright (c) 2008-2024 shimat and the OpenCvSharp contributors.

  Licensed under the Apache License, Version 2.0; full text at:
      http://www.apache.org/licenses/LICENSE-2.0

Redistributed here as the managed assembly OpenCvSharp.dll plus the native
OpenCvSharpExtern.dll (the P/Invoke surface bridging managed code to OpenCV). Used by
RizoCast Source's face-blur confidentiality mode (ADR-0035).
'@
Set-Content -Path (Join-Path $licensesDir 'OpenCvSharp.txt') -Value $opencvSharpText -Encoding UTF8

$yunetText = @'
YuNet face-detection model — models/face_detection_yunet_2023mar.onnx
Source: OpenCV Zoo, models/face_detection_yunet
        https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet
Licensed under the MIT License.

  MIT License

  Copyright (c) the YuNet / OpenCV Zoo face-detection model authors.

  Permission is hereby granted, free of charge, to any person obtaining a copy of this
  software and associated documentation files (the "Software"), to deal in the Software
  without restriction, including without limitation the rights to use, copy, modify,
  merge, publish, distribute, sublicense, and/or sell copies of the Software, and to
  permit persons to whom the Software is furnished to do so, subject to the following
  conditions:

  The above copyright notice and this permission notice shall be included in all copies
  or substantial portions of the Software.

  THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
  INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A
  PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT
  HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF
  CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE
  OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

The default detector for the face-blur confidentiality mode (ADR-0035). The Haar cascade
fallback is covered separately under OpenCV-Apache-2.0.txt.
'@
Set-Content -Path (Join-Path $licensesDir 'YuNet-model-MIT.txt') -Value $yunetText -Encoding UTF8

# Phase 5 voice-anonymization (ADR-0036) third-party notice. NWaves is a pure-managed
# (no native DLL) MIT-licensed DSP library; framework-dependent `dotnet publish` copies
# NWaves.dll into the publish root automatically, so unlike the OpenCvSharp natives there
# is no runtime/ whitelist entry — only this redistribution notice.
$nwavesText = @'
NWaves — .NET DSP library (https://github.com/ar1st0crat/NWaves)
Licensed under the MIT License.

  MIT License

  Copyright (c) 2017 Tim (ar1st0crat) and the NWaves contributors.

  Permission is hereby granted, free of charge, to any person obtaining a copy of this
  software and associated documentation files (the "Software"), to deal in the Software
  without restriction, including without limitation the rights to use, copy, modify,
  merge, publish, distribute, sublicense, and/or sell copies of the Software, and to
  permit persons to whom the Software is furnished to do so, subject to the following
  conditions:

  The above copyright notice and this permission notice shall be included in all copies
  or substantial portions of the Software.

  THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
  INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A
  PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT
  HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF
  CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE
  OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

Redistributed here as the managed assembly NWaves.dll. Used by RizoCast Source's voice
privacy mode (ADR-0036): the McAdams-coefficient LPC formant transform (root finding +
Hann window) that anonymizes captured audio before encode.
'@
Set-Content -Path (Join-Path $licensesDir 'NWaves-MIT.txt') -Value $nwavesText -Encoding UTF8

# OpenSSL (Phase 7, ADR-0037) third-party notice. libssl/libcrypto have shipped in the
# bundle since Phase 1b (RTSP TLS placeholder), but Phase 7 makes them load-bearing for
# real HTTPS/WSS/RTSPS, and the GIO TLS backend module gioopenssl.dll (copied in step 4)
# links them — so the redistribution now needs an explicit notice. OpenSSL 3.x is licensed
# under Apache-2.0 (the 3.0 relicense replaced the old OpenSSL/SSLeay dual license).
# Embedded inline (hermetic — no downloads, same rule as the LGPL / OpenCV blocks).
$opensslText = @'
OpenSSL 3.x
Licensed under the Apache License, Version 2.0.

  Copyright (c) 1998-2024 The OpenSSL Project Authors. All Rights Reserved.

  Licensed under the Apache License, Version 2.0 (the "License"); you may not use these
  files except in compliance with the License. You may obtain a copy of the License at:

      http://www.apache.org/licenses/LICENSE-2.0

  Unless required by applicable law or agreed to in writing, software distributed under
  the License is distributed on an "AS IS" BASIS, WITHOUT WARRANTIES OR CONDITIONS OF
  ANY KIND, either express or implied. See the License for the specific language
  governing permissions and limitations under the License.

The following OpenSSL 3.x dynamic libraries are redistributed unmodified in this bundle:

  runtime/bin/libssl-3-x64.dll
  runtime/bin/libcrypto-3-x64.dll
  runtime/lib/gio/modules/gioopenssl.dll   (GIO's TLS backend, linking the two above)

They provide the TLS stack for HTTPS/WSS/RTSPS (Phase 7, ADR-0037): the GIO TLS backend
(gioopenssl.dll) is what GIO loads for g_tls_certificate_new_from_pem and rtspsrc rtsps://.
'@
Set-Content -Path (Join-Path $licensesDir 'OpenSSL.txt') -Value $opensslText -Encoding UTF8

# Phase 6 NVENC (ADR-0049) third-party notice — emitted only when the bundle actually ships
# the CUDA-12 redist ($bundleNvenc). Embedded inline (hermetic — no downloads, same rule as
# the LGPL / OpenCV blocks). The redistributed runtime libraries are CUDA Toolkit
# redistributable components whose redistribution is permitted under the NVIDIA CUDA Toolkit
# EULA (Attachment A "Distributable Software"); the GPU driver itself is NOT bundled.
if ($bundleNvenc) {
    $cudaText = @'
NVIDIA CUDA Toolkit redistributable components

The following dynamic libraries in runtime/bin are NVIDIA CUDA Toolkit 12.x
redistributable components, bundled to provide ABI-matched CUDA for the GStreamer
nvcodec plugin (NVENC: nvh264enc / nvav1enc, and nvjpegenc):

  nvrtc64_120_0.dll
  nvrtc-builtins64_12*.dll      (minor version paired with nvrtc64_120_0.dll)
  nvjpeg64_12.dll
  nvJitLink_120_0.dll           (when present — nvrtc 12.4+ dependency only)

  Copyright (C) NVIDIA Corporation. All rights reserved.

These libraries are part of the NVIDIA CUDA Toolkit and are governed by the
NVIDIA CUDA Toolkit End User License Agreement (EULA):

  https://docs.nvidia.com/cuda/eula/

Redistribution of these specific runtime libraries is permitted under the EULA's
redistributable-software terms (Attachment A, "Distributable Software"). They are
redistributed here unmodified.

The NVIDIA GPU driver itself — including nvcuda.dll, nvEncodeAPI64.dll and
nvcuvid.dll — is NOT bundled. Those are GPU-driver components and remain
operator-provisioned (install the NVIDIA driver on the target machine). See
docs/hardware-encoding.md and ADR-0049 for the bundled-redist vs driver boundary.
'@
    Set-Content -Path (Join-Path $licensesDir 'NVIDIA-CUDA-redist.txt') -Value $cudaText -Encoding UTF8
}

# run.bat: convenience launcher that mirrors what GstRuntime.EnsureInitialized does
# programmatically. Operators who prefer an explicit entry point (or who script
# Source.Host via Task Scheduler / sc.exe) can call this instead of Source.Host.exe.
$runBat = @"
@echo off
REM RizoCast Source - portable launcher.
REM GstRuntime configures PATH / GST_PLUGIN_PATH_1_0 programmatically when it
REM detects the sibling runtime/ folder (ADR-0013), so this script is a
REM convenience: it sets the same vars in the shell so child tools (e.g.
REM gst-inspect-1.0 in runtime\bin) inherit them when launched from this window.
setlocal
set PATH=%~dp0runtime\bin;%PATH%
set GST_PLUGIN_PATH_1_0=%~dp0runtime\lib\gstreamer-1.0
set GST_PLUGIN_SYSTEM_PATH_1_0=
"%~dp0Source.Host.exe" %*
"@
# Batch files require CRLF line endings on Windows or cmd.exe parses them as a
# single physical line. PowerShell's Set-Content with -Encoding ASCII writes
# CRLF on Windows by default via [Environment]::NewLine, which is what we want.
$runBat = $runBat -replace "`r?`n", "`r`n"
Set-Content -Path (Join-Path $OutputDir 'run.bat') -Value $runBat -Encoding ASCII -NoNewline

# install-service.bat / uninstall-service.bat: register the SAME portable EXE as a Windows
# Service (TDD §Hosting modes; Phase 3 operational hardening). The host already calls
# AddWindowsService() (SCM-context aware), and Main anchors CWD to the EXE dir, so a
# service-hosted Source resolves ./data/ inside the bundle exactly like a double-click —
# no separate "service build". sc.exe create needs elevation, so the bat self-checks for
# admin first. Service name MUST match Program.cs's options.ServiceName ("RizoCast.Source").
#
# binPath quoting: sc.exe requires a space after `binPath= ` and the inner EXE path escaped
# with \" when the value carries arguments; %~dp0 already ends with a backslash. start= demand
# (manual) + obj= LocalSystem are the safe defaults — the operator flips to auto-start once
# Session-0 capture access is verified (services run in Session 0 where local camera/mic may
# be inaccessible; called out in the install echo + docs).
$installSvcBat = @"
@echo off
setlocal
REM RizoCast Source - install the portable bundle as a Windows Service (TDD Hosting modes).
REM Must run elevated: sc.exe create requires administrator rights.
net session >nul 2>&1
if %errorlevel% neq 0 (
  echo This script must be run as Administrator.
  echo Right-click install-service.bat and choose "Run as administrator".
  pause
  exit /b 1
)
set "SVC=RizoCast.Source"
set "EXE=%~dp0Source.Host.exe"
set "CFG=%~dp0data\source.config.json"
sc create "%SVC%" binPath= "\"%EXE%\" --config \"%CFG%\"" start= demand obj= LocalSystem DisplayName= "RizoCast Source"
if %errorlevel% neq 0 (
  echo Failed to create service "%SVC%" ^(already installed? run uninstall-service.bat first^).
  exit /b %errorlevel%
)
sc description "%SVC%" "RizoCast Source host (capture / encode / RTSP server) - portable bundle service."
echo.
echo Service "%SVC%" installed: start type = demand (manual), account = LocalSystem.
echo   Start:  sc start %SVC%      (or services.msc)
echo   Stop:   sc stop %SVC%
echo NOTE: Windows services run in Session 0, where local capture hardware (camera/mic)
echo       may be inaccessible. Verify capture works in service mode before relying on it.
endlocal
"@
$installSvcBat = $installSvcBat -replace "`r?`n", "`r`n"
Set-Content -Path (Join-Path $OutputDir 'install-service.bat') -Value $installSvcBat -Encoding ASCII -NoNewline

$uninstallSvcBat = @"
@echo off
setlocal
REM RizoCast Source - stop and remove the Windows Service installed by install-service.bat.
net session >nul 2>&1
if %errorlevel% neq 0 (
  echo This script must be run as Administrator.
  echo Right-click uninstall-service.bat and choose "Run as administrator".
  pause
  exit /b 1
)
set "SVC=RizoCast.Source"
sc stop "%SVC%" >nul 2>&1
sc delete "%SVC%"
if %errorlevel% neq 0 (
  echo Failed to delete service "%SVC%" ^(not installed?^).
  exit /b %errorlevel%
)
echo Service "%SVC%" removed.
endlocal
"@
$uninstallSvcBat = $uninstallSvcBat -replace "`r?`n", "`r`n"
Set-Content -Path (Join-Path $OutputDir 'uninstall-service.bat') -Value $uninstallSvcBat -Encoding ASCII -NoNewline

# (BUILD-INFO.txt removed 2026-06-22: the GStreamer version + publish time it carried are
# already recorded in runtime/LICENSES/README.txt, and its gstreamer-root line leaked the
# build machine's local path into the redistributable. No runtime dependency on the stamp.)

# -------------------- 6. Summary ----------------------------------------------------

Write-Step "Summary"
$totalBytes = (Get-ChildItem $OutputDir -Recurse -File | Measure-Object Length -Sum).Sum
$totalMB = [math]::Round($totalBytes / 1MB, 1)
$fileCount = (Get-ChildItem $OutputDir -Recurse -File).Count
Write-Host "  Output: $OutputDir"
Write-Host "  Size:   $totalMB MB ($fileCount files)"
Write-Host "  Launch: $(Join-Path $OutputDir 'run.bat')  (or Source.Host.exe directly)"
Write-Host "  Service: install-service.bat / uninstall-service.bat  (run as Administrator)"
Write-Host ""
Write-Host "Done." -ForegroundColor Green
