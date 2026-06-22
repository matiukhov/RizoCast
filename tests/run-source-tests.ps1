<#
.SYNOPSIS
PowerShell wrapper for the RizoCast Source integration test suite. Single entry point
for both ad-hoc operator runs (targeted layout + long duration) and the smoke suite.

.DESCRIPTION
Two modes:

1. Suite mode (-Suite default) — runs the full xUnit suite (all [Fact]s in the
   project, ~70 s). On the ADR-0057 split-pool / ADR-0058 audio-only contract this is
   8 [Fact]s: SourceApiTests (HTTP-API config/sources/devices projection), StateFeedTests
   (state WebSocket snapshot), and the RTSP-wire cases Smoke_H264Aac_Stereo_Describes,
   Smoke_TestMode_NoCaptureHardware_Describes, AudioOnly_TestAudio_Mounts_AudioOnlySdp,
   Routing_H264Aac_OneByTwo_Stereo_FftPeaksMatchPlan and
   BurstCapture_H264Aac_OneByTwo_Stereo_CapturesFramesAndJsonl. Configurable_FromEnv is
   the 8th but no-ops in this mode (its RIZOCAST_IT_LAYOUT gate is unset).

2. Targeted mode (-Layout ...) — sets RIZOCAST_IT_* env vars and runs only the
   Configurable_FromEnv test. Use for measurement runs: e.g. 60 minutes of stereo with
   bursts every 10 s to chart A/V drift over time.

.PARAMETER Layout
Run-selector token, REQUIRED to trigger Configurable_FromEnv (the test no-ops without it).
Valid: 1x2, 1x4, 1x8, 2x4, 2x8, 4x4, 4x8. NOTE: since ADR-0057 (i) retired audio.layout on
the Source side, this token no longer shapes the audio — it is only the marker that selects
the targeted run. The actual audio channel shape comes from -SourceChannelCount (the device
concatenates source channels into <=4-ch tracks). Kept as a closed set for call-site stability.

.PARAMETER SourceChannelCount
Test-audio source channel count — the real driver of the device's audio shape (ADR-0057 (i):
concatenated into <=4-ch tracks). 1..8. Default 2.

.PARAMETER Preset
Encoder preset. Valid: h264-aac, av1-opus. Default h264-aac.

.PARAMETER DurationSeconds
Single-case duration. Mutually exclusive with -DurationMinutes.

.PARAMETER DurationMinutes
Single-case duration in minutes (convenience for long runs). Converted to seconds
before being passed to the test.

.PARAMETER BurstIntervalSec
Wall-clock-aligned burst interval, seconds. 0 = no bursts. Default 0.

.PARAMETER OutputDir
Where to store BMP + JSON-Lines artifacts. Default = under %TEMP%/rizocast-it/.

.PARAMETER MaxAvDriftMs
Optional pass/fail threshold for audio↔video PTS drift. When set and any burst's
|ptsDeltaMs| exceeds this value, the test fails. Default = unset (data collection only).

.PARAMETER Suite
Suite name. Currently only 'default' supported — runs the full test class.

.PARAMETER BinaryPath
Override path to Source.Host.exe. Sets RIZOCAST_IT_BINARY env var. When unset the
fixture auto-detects (dev build → portable bundle fallback).

.PARAMETER LiveHardware
Switch off the test-mode synthetic source and run against the operator's real camera /
microphone. Enables instrumentation overlay (timeoverlay + clockoverlay on every captured
frame) + audio burst injection (8 kHz / 100 ms / 0.7 amp at every k*BurstIntervalSec of
producer running-time, k>=1) so BurstDetector + BurstCapture work unchanged against the
live stream.

Operator workflow:
1. First, populate source.config.json with real capture device IDs by either:
   (a) Running Source.Host once and saving via the SourceAdminClient UI, or
   (b) Letting the SourceStartupHostedService seeder fill them automatically on first
       launch with empty IDs.
2. The wrapper writes a per-test config with -LiveHardware semantics (instrumentation on,
   testMode off) using the device IDs from that pre-populated config — TODO once
   device-id env-var plumbing lands. For now, set RIZOCAST_IT_BINARY to a build that has
   already been launched at least once on this machine so the host's seeder fills the
   IDs at startup before runtime/start.

.EXAMPLE
# Quick smoke
tests/run-source-tests.ps1 -Suite default

.EXAMPLE
# 60-minute drift measurement on stereo
tests/run-source-tests.ps1 -Layout 1x2 -Preset h264-aac -DurationMinutes 60 `
  -BurstIntervalSec 10 -OutputDir D:\drift-runs\stereo-60min

.EXAMPLE
# CI gate: 30 s burst test with hard drift threshold
tests/run-source-tests.ps1 -Layout 1x2 -DurationSeconds 30 `
  -BurstIntervalSec 5 -MaxAvDriftMs 100

.EXAMPLE
# Live-hardware drift run (real camera + mic, instrumentation overlay + burst on)
tests/run-source-tests.ps1 -Layout 1x2 -Preset h264-aac -DurationMinutes 5 `
  -BurstIntervalSec 10 -LiveHardware -OutputDir D:\drift-runs\live-5min
#>

param(
    [ValidateSet('1x2','1x4','1x8','2x4','2x8','4x4','4x8')]
    [string]$Layout,

    [ValidateRange(1, 8)]
    [int]$SourceChannelCount = 2,

    [ValidateSet('h264-aac','av1-opus')]
    [string]$Preset = 'h264-aac',

    [int]$DurationSeconds,

    [int]$DurationMinutes,

    [int]$BurstIntervalSec = 0,

    [string]$OutputDir,

    [int]$MaxAvDriftMs,

    [ValidateSet('default')]
    [string]$Suite,

    [string]$BinaryPath,

    [switch]$LiveHardware
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Resolve repo root from the script location. The csproj path below is relative to it,
# matching the layout documented in plans/keen-puzzling-hollerith.md.
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$csproj = Join-Path $repoRoot 'tests\RizoCast.Source.IntegrationTests\RizoCast.Source.IntegrationTests.csproj'

if (-not (Test-Path $csproj)) {
    throw "Test project not found at $csproj. Run from repo root or move the wrapper."
}

# Env var setup. Cleared at the end of the script to keep this shell session pristine
# for subsequent invocations.
$envSnapshot = @{
    'RIZOCAST_IT_LAYOUT'                = $env:RIZOCAST_IT_LAYOUT
    'RIZOCAST_IT_PRESET'                = $env:RIZOCAST_IT_PRESET
    'RIZOCAST_IT_SOURCE_CHANNELS'       = $env:RIZOCAST_IT_SOURCE_CHANNELS
    'RIZOCAST_IT_DURATION_SEC'          = $env:RIZOCAST_IT_DURATION_SEC
    'RIZOCAST_IT_BURST_INTERVAL_SEC'    = $env:RIZOCAST_IT_BURST_INTERVAL_SEC
    'RIZOCAST_IT_OUTPUT'                = $env:RIZOCAST_IT_OUTPUT
    'RIZOCAST_IT_MAX_DRIFT_MS'          = $env:RIZOCAST_IT_MAX_DRIFT_MS
    'RIZOCAST_IT_BINARY'                = $env:RIZOCAST_IT_BINARY
    'RIZOCAST_IT_LIVE_HARDWARE'         = $env:RIZOCAST_IT_LIVE_HARDWARE
}

try {
    if ($BinaryPath) {
        if (-not (Test-Path $BinaryPath)) {
            throw "BinaryPath '$BinaryPath' does not exist."
        }
        $env:RIZOCAST_IT_BINARY = $BinaryPath
    }

    if ($Suite -eq 'default') {
        # Suite mode runs the entire test class. No env vars beyond the optional
        # BinaryPath are set — each [Fact] uses its own hardcoded parameters. The
        # Configurable_FromEnv [Fact] no-ops when RIZOCAST_IT_LAYOUT is unset, so it
        # doesn't disturb the suite run.
        Write-Host "==> Running default suite (HTTP-API + State-WS + Smoke + AudioOnly + Routing + BurstCapture)" -ForegroundColor Cyan
        & dotnet test $csproj -c Debug --logger "console;verbosity=normal"
        $exit = $LASTEXITCODE
    }
    elseif ($Layout) {
        # Targeted mode. Compute final duration.
        if ($DurationMinutes -and $DurationSeconds) {
            throw "Specify exactly one of -DurationSeconds or -DurationMinutes."
        }
        $finalDurationSec = if ($DurationMinutes) { $DurationMinutes * 60 } elseif ($DurationSeconds) { $DurationSeconds } else { 5 }

        $env:RIZOCAST_IT_LAYOUT             = $Layout
        $env:RIZOCAST_IT_PRESET             = $Preset
        $env:RIZOCAST_IT_SOURCE_CHANNELS    = "$SourceChannelCount"
        $env:RIZOCAST_IT_DURATION_SEC       = "$finalDurationSec"
        $env:RIZOCAST_IT_BURST_INTERVAL_SEC = "$BurstIntervalSec"
        if ($OutputDir)      { $env:RIZOCAST_IT_OUTPUT       = $OutputDir }
        if ($PSBoundParameters.ContainsKey('MaxAvDriftMs')) {
            $env:RIZOCAST_IT_MAX_DRIFT_MS = "$MaxAvDriftMs"
        }
        if ($LiveHardware) {
            # Switch off the test-mode synthetic source and enable instrumentation
            # overlay + burst on the real producer pipeline. Configurable_FromEnv reads
            # this env var and forwards it to ConfigBuilder.Build's liveHardware param.
            $env:RIZOCAST_IT_LIVE_HARDWARE = 'true'
        }

        Write-Host "==> Running targeted case:" -ForegroundColor Cyan
        Write-Host "    Layout=$Layout  Preset=$Preset  SourceChannels=$SourceChannelCount"
        Write-Host "    Duration=${finalDurationSec}s  BurstInterval=${BurstIntervalSec}s"
        Write-Host "    LiveHardware=$([bool]$LiveHardware)"
        if ($OutputDir)   { Write-Host "    OutputDir=$OutputDir" }
        if ($PSBoundParameters.ContainsKey('MaxAvDriftMs')) {
            Write-Host "    MaxAvDriftMs=$MaxAvDriftMs (pass/fail threshold)"
        } else {
            Write-Host "    MaxAvDriftMs=unset (data collection only)"
        }

        & dotnet test $csproj -c Debug --logger "console;verbosity=normal" --filter "FullyQualifiedName~Configurable_FromEnv"
        $exit = $LASTEXITCODE
    }
    else {
        throw "Specify either -Suite default or -Layout <token>. Get-Help tests/run-source-tests.ps1 -Detailed for usage."
    }

    if ($exit -ne 0) {
        Write-Host ""
        Write-Host "Test run FAILED (exit code $exit). Check the console output above + temp logs:" -ForegroundColor Red
        Write-Host "  $env:TEMP\rizocast-it\<latest-runId>\<test-name>\host-stdout.log"
        exit $exit
    }
    Write-Host ""
    Write-Host "Test run succeeded." -ForegroundColor Green
}
finally {
    # Restore env snapshot so the operator's shell isn't polluted across runs.
    foreach ($key in $envSnapshot.Keys) {
        [Environment]::SetEnvironmentVariable($key, $envSnapshot[$key])
    }
}
