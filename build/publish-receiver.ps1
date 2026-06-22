# RizoCast Receiver - portable Win x64 publish (mirror of publish-source.ps1).
#
# Produces a self-contained-on-disk folder for the Receiver process. The bundle runs
# on a target Windows 10/11 x64 host with .NET 10 runtime pre-installed; no
# GStreamer/MSI install of any kind required. Layout:
#   - framework-dependent dotnet publish of Receiver.Host (win-x64)
#   - WebClient (Vite build → wwwroot/) when clients/WebClient/ exists (Phase 2 W2.5+)
#   - a *curated* subset of GStreamer 1.29.x MSVC x64 runtime, narrower than the Source
#     bundle: no capture device plugins, no encoders, no test sources, no preview
#     branch DLLs. Receiver only depayloads RTSP + muxes (matroska / mp4 / cmaf).
#   - LICENSES/ directory satisfying LGPL-2.1 redistribution
#   - run.bat convenience launcher
#
# Plugin set rationale — what differs from publish-source.ps1:
#   IN:   rtspsrc (gstrtsp), rtp depayloaders (gstrtp + gstrsrtp for AV1), matroskamux,
#         mp4mux (gstisomp4), cmafmux / isofmp4mux / dashmp4mux (gstisobmff, Rust per
#         OQ2 — dashsink2 was rejected, see master-tracker.md Phase 2 entry), parsers
#         (h264parse, av1parse, aacparse, opusparse), audioconvert / audioresample /
#         videoconvertscale for post-depay format adaptation.
#   OUT:  mediafoundation / directshow / wasapi / decklink (no capture on Receiver),
#         qsv / rav1e / x264 / libav encoders (no encoding on Receiver), gstinter
#         (Source's inter-element fan-out), gstaudiomixmatrix (Source's audio layout
#         matrix), videotestsrc / audiotestsrc (Source-side probes), gstjpeg (Source's
#         preview branch), gstlevel (Source's preview tap), gstcuda / gstd3d12 /
#         gstd3dshader / gstgl / gstnvcodec / gstdecklink (no GPU paths needed),
#         gstrtspclientsink (Receiver only pulls).
#   KEPT: glib stack, openssl/srtp2 (RTSP TLS placeholder), xml2 (transitive), orc,
#         gstwebrtc-1.0-0.dll + gstrtspserver-1.0-0.dll (the in-repo gstreamer-sharp
#         fork's ObjectManager.Initialize() eagerly registers EVERY namespace's GTypes
#         on the first managed `Gst.*` cctor — `Gst.App.AppSink..cctor` chains into
#         `Gst.RtspServer.RTSPAddressPool.gst_rtsp_address_pool_get_type()`, so the
#         RtspServer DLL is REQUIRED at managed-init time even though Receiver never
#         serves RTSP. Same constraint as gstwebrtc-1.0-0.dll. Pre-2026-05-20 the
#         RtspServer DLL was intentionally omitted on the false-but-reasonable
#         assumption that "Receiver is a client" — that broke `new AppSink(...)`
#         inside `DashBranch.AttachStream` with TypeInitializationException →
#         DllNotFoundException. See master-tracker 2026-05-20 §"Receiver AppSink
#         cctor".
#
# No post-publish self-check is run (removed 2026-05-28): the old gst-inspect
# MUST-tier loop + `--check-runtime` smoke wasted time and gave false-green — neither
# exercises the lazily-loaded media-plane plugins where missing DLLs actually surface
# (e.g. cmafmux/appsink only load when DashBranch builds). Real validation = running
# Receiver.Host against the bundle (manual gate step). The KEPT-list above (esp. the
# gstwebrtc + gstrtspserver managed-init constraint) is the durable record of which
# DLLs the bindings need.
#
# See: ADR-0013 (docs/adr/0013-portable-distribution-windows-x64.md) for the
# overall portable-distribution rationale; this script applies the same recipe to
# the Receiver projects.

[CmdletBinding()]
param(
    # Override the GStreamer source root. Defaults to GSTREAMER_1_0_ROOT_MSVC_X86_64 env
    # var, then to the canonical MSI install location.
    [string]$GStreamerRoot,

    # Override the publish destination. Default: <repo>/publish/receiver.
    [string]$OutputDir,

    # Skip the WebClient npm build step. Auto-engaged when clients/WebClient/ does not
    # exist yet (Phase 2 W2.5 creates the project). When explicitly passed, the script
    # still expects wwwroot/ to be current.
    [switch]$SkipFrontend
)

$ErrorActionPreference = 'Stop'

# Repo root = parent of build/ directory containing this script.
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $RepoRoot

# -------------------- Whitelist ----------------------------------------------------
# Subset of publish-source.ps1's whitelist. Comments explain *why each entry is kept*
# rather than rehashing what the entry does — see publish-source.ps1 for full
# element-level commentary.

# Core gstreamer libraries (runtime/bin). Most of the Source set is still required
# because the in-repo gstreamer-sharp bindings load the same managed surface
# regardless of which plugins are used; the GObject/GLib stack and the
# media-type subsystems are non-negotiable. Server-side RTSP libs
# (gstrtspserver) are intentionally omitted — Receiver consumes via rtspsrc, never
# hosts. D3D11/D3D12/GPU-helper libs are omitted because Receiver has no encode /
# capture path; if a future ingest decoder requires D3D, re-add them here.
$RuntimeBinFiles = @(
    # gstreamer core + base subsystems
    'gstreamer-1.0-0.dll',
    'gstbase-1.0-0.dll',
    'gstcontroller-1.0-0.dll',
    'gstnet-1.0-0.dll',
    # media-type subsystems pulled in by RTP depayloaders + parsers + muxers
    'gstvideo-1.0-0.dll',
    'gstaudio-1.0-0.dll',
    'gstapp-1.0-0.dll',
    'gsttag-1.0-0.dll',
    'gstpbutils-1.0-0.dll',
    'gstriff-1.0-0.dll',
    'gstfft-1.0-0.dll',
    'gstallocators-1.0-0.dll',
    'gstinsertbin-1.0-0.dll',
    # codec helpers (h264parse / av1parse / aacparse / opusparse pull these)
    'gstcodecparsers-1.0-0.dll',
    'gstcodecs-1.0-0.dll',
    # RTP/RTSP client family — rtspsrc + RTP session management + depayloaders.
    'gstrtp-1.0-0.dll',
    'gstrtsp-1.0-0.dll',
    'gstsdp-1.0-0.dll',
    # gstrtspserver-1.0-0.dll: Receiver does NOT serve RTSP (it consumes via rtspsrc),
    # so functionally this DLL would be omittable. BUT the in-repo gstreamer-sharp
    # fork's ObjectManager.Initialize() eagerly registers EVERY GType in EVERY
    # bundled namespace on the first managed `Gst.*` cctor (verified 2026-05-20:
    # `Gst.App.AppSink..cctor()` → `GtkSharp.GstreamerSharp.ObjectManager.Initialize()`
    # → `Gst.RtspServer.RTSPAddressPool.gst_rtsp_address_pool_get_type()`
    # → `DllNotFoundException: gstrtspserver-1.0-0.dll`). Same eager-init pattern
    # as `gstwebrtc-1.0-0.dll` immediately below; same fix (bundle the DLL, never
    # actually load any RtspServer element). Without it the FIRST live `new
    # AppSink(...)` inside `DashBranch.AttachStream` throws TypeInitializationException
    # and the whole Receiver runtime fails at RtspDiscover. ~140 KB extra payload.
    'gstrtspserver-1.0-0.dll',
    # ISO BMFF / DASH packaging libs for cmafmux + mp4mux + dashmp4mux.
    'gstadaptivedemux-1.0-0.dll',
    'gsturidownloader-1.0-0.dll',
    'gstisoff-1.0-0.dll',
    'gstmpegts-1.0-0.dll',
    # WebRTC subsystem: same constraint as Source — Gst.Application..cctor p/invokes
    # gst_webrtc_session_description_get_type from this DLL even though RizoCast
    # never uses WebRTC elements. Without it, GstRuntime.EnsureInitialized throws
    # TypeInitializationException → DllNotFoundException on the first managed
    # gstreamer-sharp call (Receiver inherits this via the shared in-repo fork).
    'gstwebrtc-1.0-0.dll'
)

# GLib stack + low-level support libraries — same as Source. Non-negotiable because
# GStreamer is GObject all the way down.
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
    # XML lib — kept because some gst-plugins-rs DLLs pull it transitively for
    # CMAF/dashmp4mux config parsing. Skipping would surface as a non-obvious
    # plugin-load failure when DashBranch first builds the cmafmux chain.
    'xml2-*.dll',
    # OpenSSL — RTSP TLS (rtspsrc supports rtsps://) and is a transitive dep of
    # several gst-plugins-rs DLLs.
    'libssl-*-x64.dll',
    'libcrypto-*-x64.dll',
    # SRTP for RTSP TLS placeholder. Same as Source.
    'srtp2-*.dll'
)

# Plugin-specific upstream libraries. Narrower than Source's set — Receiver does
# not encode (no x264, no ffmpeg suite, no jpeg). But two libs are still needed
# for parser/mux operations the Receiver does perform:
$PluginLibFiles = @(
    # libopus header parser. gstopusparse.dll's actual missing-dep at load time
    # (verified via PE import scan): opusparse calls into libopus to validate
    # the Opus header on each AU. We do not USE the encoder side, but the parser
    # links the same shared library — there is no parse-only build of libopus
    # in the upstream MSVC bundle.
    'opus-0.dll',
    # bzip2 compression. gstmatroska.dll's actual missing-dep at load time: the
    # Matroska container spec supports per-block bzip2 compression and the
    # plugin links libbz2 unconditionally even when only the muxer is needed.
    # Without this DLL, gstmatroska refuses to load and matroskamux is absent
    # from the registry — the Phase 2 W2.3 recording default fails fast at
    # runtime/start with `pipeline_build_failed`.
    'bz2.dll'
)

# GStreamer plugins (runtime/lib/gstreamer-1.0). Receiver subset — minimal vs Source.
$PluginFiles = @(
    # Core pipeline plumbing: queue, tee, fakesink, identity, filesink, filesrc,
    # capsfilter, multiqueue, valve. Used everywhere in the Receiver branch-manager
    # topology that lands in W2.2 (and already by rtspsrc internally).
    'gstcoreelements.dll',
    # appsink — used by future MpdWriter / branch-manager glue to observe segment
    # cadence for the LL-DASH MPD updater. Bundling now keeps the W2.3 plumbing
    # change a no-op for this script.
    'gstapp.dll',
    # Caps type discovery — required for RTSP DESCRIBE → pad-added negotiation
    # (rtspsrc auto-plugs depayloaders via typefind).
    'gsttypefindfunctions.dll',
    # Format adaptation between depay/parse output and mux input. videorate is
    # included because cmafmux can require a steady-frame-rate input depending on
    # the configured chunk duration; the drop-only mode is harmless on a properly
    # synchronised RTSP stream.
    'gstvideoconvertscale.dll',
    'gstvideorate.dll',
    'gstaudioconvert.dll',
    'gstaudioresample.dll',
    # Post-depay AU/NALU normalisation. h264parse + av1parse live in
    # gstvideoparsersbad; aacparse in gstaudioparsers; opusparse in its own DLL.
    'gstvideoparsersbad.dll',
    'gstaudioparsers.dll',
    'gstopusparse.dll',
    # RTP family. gstrtp covers H.264 + AAC (rtpmp4gdepay, the MPEG4-GENERIC
    # variant matching Source's rtpmp4gpay) + Opus (rtpopusdepay). gstrsrtp is
    # the Rust-based plugin hosting rtpav1pay / rtpav1depay (canonical AV1 over
    # RTP per IETF AV1 RTP payload draft). gstrtpmanager provides the
    # jitterbuffer + session management that rtspsrc auto-plugs.
    'gstrtp.dll',
    'gstrsrtp.dll',
    'gstrtpmanager.dll',
    # RTSP client source (rtspsrc). gstrtspclientsink is INTENTIONALLY OMITTED
    # — Receiver only pulls, never pushes.
    'gstrtsp.dll',
    # Recording muxers. gstmatroska is the default container per phase-2-plan §OQ4
    # (matroskamux streamable=true — crash-resilient without finalize). gstisomp4
    # is the LGPL non-fragmented MP4/QT family (mp4mux + qtmux), kept for the
    # `mp4-fragmented` recording variant when an operator opts out of matroska.
    'gstmatroska.dll',
    'gstisomp4.dll',
    # LL-DASH packaging. gstisobmff (Rust, MPL) hosts cmafmux + dashmp4mux +
    # isofmp4mux — Phase 2 W2.3 uses cmafmux per Representation and writes the
    # MPD manifest from managed code (rejecting dashsink2 per master-tracker
    # Phase 2 entry / OQ2 ratification 2026-05-18).
    'gstisobmff.dll',
    # Core tracers — same opt-in rationale as Source. Tiny DLL, dormant unless
    # GST_TRACERS env var is set.
    'gstcoretracers.dll',
    # Playback / decodebin family — kept for ad-hoc operator diagnostics
    # (e.g. piping the Receiver-side recording back into a debug player via
    # gst-launch from runtime/bin). Not on the load-bearing media path.
    'gstplayback.dll'
)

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

function Copy-WhitelistFiles {
    param(
        [string]$SourceDir,
        [string]$DestDir,
        [string[]]$Patterns,
        [string]$Category
    )
    if ($Patterns.Count -eq 0) {
        Write-Host ("  {0}: (none)" -f $Category)
        return
    }
    $copied = 0
    $missing = @()
    foreach ($pattern in $Patterns) {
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

# WebClient discovery. Phase 2 W2.5 creates clients/WebClient/; before that, the
# script auto-skips the npm build so an operator publishing today gets a valid
# bundle minus the static SPA. The post-publish output still has Receiver.Host's
# wwwroot/ served by Kestrel — empty until W2.5 ships, which is fine for the
# W2.1 surface (HTTP / WS / proxy).
$WebClientDir = Join-Path $RepoRoot 'clients\WebClient'
$WebClientExists = Test-Path (Join-Path $WebClientDir 'package.json')
if ($SkipFrontend) {
    Write-Host "  WebClient: skipped (-SkipFrontend)"
} elseif (-not $WebClientExists) {
    Write-Host "  WebClient: not present (Phase 2 W2.5 will create clients/WebClient/) — auto-skipping" -ForegroundColor Yellow
    $SkipFrontend = $true
} else {
    $nodeVersion = (& node --version) 2>$null
    if (-not $nodeVersion) { throw "node not found on PATH; WebClient build requires Node.js." }
    Write-Host "  node: $nodeVersion"
}

$gstRoot = Resolve-GStreamerRoot
if (-not (Test-Path (Join-Path $gstRoot 'bin\gstreamer-1.0-0.dll'))) {
    throw "GStreamer install not found at '$gstRoot'. Set GSTREAMER_1_0_ROOT_MSVC_X86_64 or pass -GStreamerRoot."
}
$gstVersion = (& (Join-Path $gstRoot 'bin\gst-inspect-1.0.exe') --version | Select-Object -First 1)
Write-Host "  GStreamer: $gstRoot ($gstVersion)"

# Version gate: parse-only sanity check (matches publish-source.ps1's behaviour
# post-2026-05-16). Specific broken versions surface when the host first loads the
# affected plugin at runtime (manual gate step), not a coarse version comparison here.
if (-not [regex]::IsMatch($gstVersion, 'gst-inspect-1\.0\s+version\s+\d+\.\d+\.\d+')) {
    throw "Could not parse GStreamer version from '$gstVersion'. Expected 'gst-inspect-1.0 version X.Y.Z'."
}

# -------------------- 2. Build frontend --------------------------------------------

if (-not $SkipFrontend) {
    Write-Step "Build WebClient (Vite → src/Receiver.Host/wwwroot)"
    Push-Location $WebClientDir
    # PS 5.1 wraps native-command stderr lines as NativeCommandError ErrorRecord;
    # combined with the script-level $ErrorActionPreference='Stop' this terminates
    # the script the moment vite prints its first ANSI-coloured progress line
    # ("vite v8.0.13 building client environment for production…") to stderr.
    # $LASTEXITCODE is the authoritative success signal for `npm install` and
    # `npm run build`; relax the preference around them and rely on the explicit
    # exit-code check below.
    $savedErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        # `npm install` (not `npm ci`) — same rationale as publish-source.ps1: avoid
        # EPERM when the Vite dev server is live.
        & npm install
        if ($LASTEXITCODE -ne 0) { throw "npm install failed (exit $LASTEXITCODE)" }
        & npm run build
        if ($LASTEXITCODE -ne 0) { throw "npm run build failed (exit $LASTEXITCODE)" }
    } finally {
        Pop-Location
        $ErrorActionPreference = $savedErrorAction
    }
} else {
    Write-Step "Skip WebClient build"
}

# -------------------- 2b. Guard: Receiver.Host must not be running ---------------
# WebClient rebuild (step 2) always completes first so the latest UI assets are
# current on disk. The heavy publish steps — dotnet publish, GStreamer copy —
# require the output directory to be writable, which they cannot be
# if Receiver.Host.exe is running from publish/receiver and holding a lock on
# its own files. Fail here with a clear message rather than letting Remove-Item
# raise an obscure access-denied mid-publish.

Write-Step "Check: Receiver.Host running state"
$runningHost = Get-Process -Name 'Receiver.Host' -ErrorAction SilentlyContinue
if ($runningHost) {
    # Host is live: full dotnet publish would fail (EXE locked). Instead, hot-swap
    # only the static frontend assets — ASP.NET Core's static-file middleware serves
    # them directly from disk, so no restart is needed for a UI-only update.
    $pids = ($runningHost | ForEach-Object { $_.Id }) -join ', '
    Write-Host "  Receiver.Host is running (PID $pids) — hot-swapping frontend assets only" -ForegroundColor Yellow

    if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'publish\receiver' }
    $publishWwwroot = Join-Path $OutputDir 'wwwroot'
    if (Test-Path $publishWwwroot) {
        $srcWwwroot = Join-Path $RepoRoot 'src\Receiver.Host\wwwroot'
        Copy-Item -Path (Join-Path $srcWwwroot '*') -Destination $publishWwwroot -Recurse -Force
        Write-Host "  Copied: $srcWwwroot → $publishWwwroot" -ForegroundColor Green
        Write-Host "  Full publish skipped (host is live). Restart Receiver.Host for binary/plugin changes."
    } else {
        Write-Host "  Publish dir not found at $publishWwwroot — run a full publish first with Receiver.Host stopped." -ForegroundColor Yellow
    }
    exit 0
}
Write-Host "  Receiver.Host: not running — proceeding with full publish"

# -------------------- 3. dotnet publish (framework-dependent win-x64) --------------

if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'publish\receiver' }
Write-Step "Publish Receiver.Host → $OutputDir"

if (Test-Path $OutputDir) {
    Remove-Item -Recurse -Force $OutputDir
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

# Flags rationale identical to Source.Host:
#   -r win-x64           → ADR-0013 win-x64-only scope
#   --self-contained false → .NET 10 is operator-provisioned (saves ~70 MB)
#   /p:PublishSingleFile=false → native runtime/ must be filesystem-adjacent to EXE
& dotnet publish 'src\Receiver.Host\Receiver.Host.csproj' `
    --configuration Release `
    --runtime win-x64 `
    --self-contained false `
    /p:PublishSingleFile=false `
    --output $OutputDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }

# -------------------- 4. Copy curated GStreamer runtime ----------------------------

Write-Step "Copy GStreamer runtime (curated whitelist — Receiver subset)"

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

# gst-inspect-1.0.exe ships for operator diagnostics on the target machine.
Copy-Item -LiteralPath (Join-Path $srcBin 'gst-inspect-1.0.exe') -Destination $runtimeBin -Force

# GIO TLS backend (Phase 7 / RTSPS, ADR-0037). The bin-level OpenSSL DLLs
# (libssl-*/libcrypto-*) are already in $SupportLibFiles, but GIO's TLS implementation
# lives in a SEPARATE loadable module — lib/gio/modules/gioopenssl.dll — that GIO
# discovers at runtime. Without it the relocated bundle's GIO has NO TLS backend, so
# rtspsrc cannot pull rtsps:// streams even though every bin DLL is present (Receiver's
# only TLS consumer is rtspsrc; it never serves HTTPS itself, but the GIO backend is the
# same prerequisite).
#
# Placement: GIO on Windows auto-discovers modules at <dir-of-gio-2.0-0.dll>/../lib/gio/modules,
# i.e. runtime/bin/../lib/gio/modules == runtime/lib/gio/modules. Dropping the module
# there is sufficient — NO env var (GIO_MODULE_DIR / GIO_EXTRA_MODULES) is needed. This
# auto-discovery-relative-to-gio-2.0-0.dll assumption is what the bundle TLS host-smoke
# at the Phase 7 gate confirms (rtsps:// ingest against an operator cert).
#
# MUST-tier fail-fast, mirroring Copy-WhitelistFiles' hard gate: a missing module on a
# Phase-7 bundle means rtsps:// silently has no TLS backend on the target, worse than a
# loud publish-time failure. gio-2.0-0.dll is in $SupportLibFiles above, so the bin half
# of the GIO TLS stack is guaranteed copied.
$srcGioModule = Join-Path $gstRoot 'lib\gio\modules\gioopenssl.dll'
$dstGioModules = Join-Path $OutputDir 'runtime\lib\gio\modules'
if (-not (Test-Path $srcGioModule)) {
    throw "GIO TLS backend module not found at '$srcGioModule'. Required for Phase 7 RTSPS ingest (rtspsrc rtsps://, ADR-0037) — the bundle's GIO would have no TLS backend without it. This GStreamer install is missing the gioopenssl GIO module."
}
New-Item -ItemType Directory -Force -Path $dstGioModules | Out-Null
Copy-Item -LiteralPath $srcGioModule -Destination $dstGioModules -Force
Write-Host "  gio tls: copied gioopenssl.dll → runtime/lib/gio/modules (GIO TLS backend, ADR-0037)"

# -------------------- 5. LICENSES + run.bat + version stamp ------------------------

Write-Step "Emit LICENSES + run.bat + version stamp"

$licensesDir = Join-Path $OutputDir 'LICENSES'
New-Item -ItemType Directory -Force -Path $licensesDir | Out-Null

# LGPL-2.1 distribution requires upstream version traceability.
$versionInfo = @"
RizoCast Receiver - portable Windows x64 distribution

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
(GstSharpBundle NuGet) is superseded by this arrangement — see ADR-0022 for
the fork rationale.

Plugin set: narrower than the Source bundle. Receiver only depayloads RTSP +
muxes (matroska / mp4-fragmented / cmaf); no capture devices, no encoders, no
GPU paths. See build/publish-receiver.ps1 header comment for the diff vs
build/publish-source.ps1.
"@
Set-Content -Path (Join-Path $licensesDir 'README.txt') -Value $versionInfo -Encoding UTF8

# TLS / certificate provisioning note (Phase 7, ADR-0037). Unconditional: the Receiver
# serves HTTPS/WSS (WebClient + API) and ingests rtsps://, but certificates are
# operator-provisioned and never bundled (TLS != auth; auth stays disabled). Appended
# rather than baked into $versionInfo so the certificate boundary reads as its own
# paragraph next to the LGPL notice.
Add-Content -Path (Join-Path $licensesDir 'README.txt') -Value @'

TLS certificates (Phase 7, ADR-0037): TLS certificates are operator-provisioned and NOT
bundled. To serve HTTPS/WSS/RTSPS, place a PFX or PEM under the host content root and set
the `tls` block in `receiver.config.json` (see contracts.md §tls / ADR-0037). The PFX
password is supplied via the env-var named in `tls.passwordSecretRef` — never store the
raw password in config. RizoCast does not generate, rotate, or ship certificates or a CA.
The bundled `runtime/lib/gio/modules/gioopenssl.dll` provides the GIO TLS backend; OpenSSL
(`libssl`/`libcrypto`) is bundled and covered under LICENSES.
'@ -Encoding UTF8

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

# OpenSSL (Phase 7, ADR-0037) third-party notice. libssl/libcrypto have shipped since
# Phase 1b (RTSP TLS placeholder), but Phase 7 makes them load-bearing for rtsps:// ingest,
# and the GIO TLS backend module gioopenssl.dll (copied in step 4) links them — so the
# redistribution now needs an explicit notice. OpenSSL 3.x is licensed under Apache-2.0
# (the 3.0 relicense replaced the old OpenSSL/SSLeay dual license). Embedded inline
# (hermetic — no downloads, same rule as the LGPL block).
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

They provide the TLS stack for rtsps:// ingest (Phase 7, ADR-0037): the GIO TLS backend
(gioopenssl.dll) is what GIO loads for rtspsrc's rtsps:// connections.
'@
Set-Content -Path (Join-Path $licensesDir 'OpenSSL.txt') -Value $opensslText -Encoding UTF8

# run.bat: convenience launcher mirroring publish-source. Operator can also
# double-click Receiver.Host.exe directly; the bat just inherits the env vars
# into the cmd window so gst-inspect-1.0 in runtime\bin picks up the bundled
# plugin path when invoked manually.
$runBat = @"
@echo off
REM RizoCast Receiver - portable launcher.
REM MediaCore.Receiver's GstRuntime helper (lands in Phase 2 W2.2) configures
REM PATH / GST_PLUGIN_PATH_1_0 programmatically when it detects the sibling
REM runtime/ folder. Setting them here too lets gst-inspect-1.0 + gst-launch-1.0
REM in runtime\bin inherit them when launched from this window for diagnostics.
setlocal
set PATH=%~dp0runtime\bin;%PATH%
set GST_PLUGIN_PATH_1_0=%~dp0runtime\lib\gstreamer-1.0
set GST_PLUGIN_SYSTEM_PATH_1_0=
"%~dp0Receiver.Host.exe" %*
"@
# CRLF for cmd.exe parser correctness — same constraint as publish-source.ps1.
$runBat = $runBat -replace "`r?`n", "`r`n"
Set-Content -Path (Join-Path $OutputDir 'run.bat') -Value $runBat -Encoding ASCII -NoNewline

$stamp = @"
gstreamer: $gstVersion
gstreamer-root: $gstRoot
published-utc: $((Get-Date).ToUniversalTime().ToString('o'))
publisher: publish-receiver.ps1
webclient-bundled: $(-not $SkipFrontend)
"@
Set-Content -Path (Join-Path $OutputDir 'BUILD-INFO.txt') -Value $stamp -Encoding UTF8

# -------------------- 6. Summary ----------------------------------------------------

Write-Step "Summary"
$totalBytes = (Get-ChildItem $OutputDir -Recurse -File | Measure-Object Length -Sum).Sum
$totalMB = [math]::Round($totalBytes / 1MB, 1)
$fileCount = (Get-ChildItem $OutputDir -Recurse -File).Count
Write-Host "  Output: $OutputDir"
Write-Host "  Size:   $totalMB MB ($fileCount files)"
Write-Host "  Launch: $(Join-Path $OutputDir 'run.bat')  (or Receiver.Host.exe directly)"
Write-Host ""
Write-Host "Done." -ForegroundColor Green
