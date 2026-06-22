# RizoCast Source integration tests - portable Win x64 publish.
#
# Produces a self-contained-on-disk folder at <repo>\publish\tests\ that runs the full
# integration-test suite (or any targeted measurement run) against a freshly-built
# Source.Host bundled inside the same directory. No assumption of a system-wide
# GStreamer install on the target machine - the bundled runtime under
# publish\tests\source\runtime\ is the canonical one both for Source.Host AND for the
# test runner's own gstreamer-sharp probe.
#
# Layout:
#   publish\tests\
#     source\                 # mirror of publish\source\ (Source.Host + curated GStreamer)
#       Source.Host.exe
#       runtime\bin\*.dll     # GStreamer native libraries
#       runtime\lib\gstreamer-1.0\*.dll
#       run.bat
#       (...)
#     runner\                 # test runner assemblies + xunit adapters + deps
#       RizoCast.Source.IntegrationTests.dll
#       RizoCast.Contracts.dll
#       gstreamer-sharp.dll + glib-sharp.dll + gio-sharp.dll
#       MathNet.Numerics.dll
#       xunit.runner.visualstudio.dll (+ testhost.dll, vstest console adapter)
#       *.runtimeconfig.json
#     runtime\                # ROOT for per-run outputs (one timestamped subfolder each)
#     run-suite.bat           # convenience launcher: default suite
#     run-targeted.bat        # convenience launcher: prompts for params
#     run-tests.ps1           # full PowerShell wrapper (suite + targeted modes)
#     README.txt              # operator-facing quick-start
#
# Strategy: thin orchestration over publish-source.ps1 (delegated for Source bundle) +
# `dotnet publish` of the test project (gives us the test adapters in runner/). The
# wrapper and bat files are emitted with hardcoded paths relative to the bundle root
# so the operator can move the entire publish\tests\ directory anywhere.
#
# Prerequisites on the target machine: .NET 10 SDK (the bundle ships framework-
# dependent test assemblies; `dotnet test` invocation against the published DLL needs
# the SDK side of the runtime, not just the shared framework). PowerShell 7+ is
# recommended for run-tests.ps1; Windows PowerShell 5.1 also works.

[CmdletBinding()]
param(
    # Override the publish destination. Default: <repo>\publish\tests.
    [string]$OutputDir,

    # Skip the Source.Host portable bundle build step. Useful when iterating on the
    # test runner side only and publish\tests\source\ is already current. The script
    # still validates the source bundle's presence before emitting launchers.
    [switch]$SkipSourceBundle,

    # Skip the npm/Vite frontend build. Passed through to publish-source.ps1 when the
    # Source bundle is rebuilt. Use when SourceAdminClient is already current.
    [switch]$SkipFrontend,

    # Skip the post-publish gst-inspect self-check inside publish-source.ps1. Honoured
    # only when -SkipSourceBundle is NOT set.
    [switch]$SkipSelfCheck
)

$ErrorActionPreference = 'Stop'

$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $RepoRoot

$publishTests = if ($OutputDir) { $OutputDir } else { Join-Path $RepoRoot 'publish\tests' }
$publishSource = Join-Path $publishTests 'source'
$publishRunner = Join-Path $publishTests 'runner'
$publishRuntime = Join-Path $publishTests 'runtime'

function Write-Step([string]$msg) {
    Write-Host ""
    Write-Host "==> $msg" -ForegroundColor Cyan
}

# -------------------- 1. Prereqs -----------------------------------------------------

Write-Step "Verify prereqs"

$dotnetVersion = (& dotnet --version) 2>$null
if (-not $dotnetVersion -or [version]($dotnetVersion.Split('-')[0]) -lt [version]'10.0.0') {
    throw "dotnet SDK 10.0+ required. Found: '$dotnetVersion'. Install from https://dotnet.microsoft.com/."
}
Write-Host "  dotnet: $dotnetVersion"

# -------------------- 2. Clean output dir --------------------------------------------

Write-Step "Clean output dir: $publishTests"
if (Test-Path $publishTests) {
    # Remove only the artifacts directories we own; preserve the user's `runtime\`
    # folder when re-publishing so they don't lose prior measurement runs by accident.
    # Operators wanting a fully fresh slate can `Remove-Item -Recurse -Force publish\tests`
    # manually. The `source\` directory is preserved when -SkipSourceBundle is set so
    # iterative work on launchers/runner doesn't need a 30 s Source rebuild each round.
    # The .ps1 launcher scripts now live inside runner/, but earlier bundle
    # versions wrote them at the top level too — include them in the cleanup so
    # stale copies don't shadow the canonical ones inside runner/.
    $cleanList = @('runner', 'run-suite.bat', 'run-targeted.bat', 'run-tests.ps1', 'run-targeted-prompts.ps1', 'README.txt')
    if (-not $SkipSourceBundle) { $cleanList = @('source') + $cleanList }
    foreach ($sub in $cleanList) {
        $p = Join-Path $publishTests $sub
        if (Test-Path $p) { Remove-Item -Recurse -Force $p }
    }
} else {
    New-Item -ItemType Directory -Path $publishTests | Out-Null
}
if (-not (Test-Path $publishRuntime)) {
    New-Item -ItemType Directory -Path $publishRuntime | Out-Null
}

# -------------------- 3. Build Source.Host portable bundle ---------------------------

if (-not $SkipSourceBundle) {
    Write-Step "Build Source.Host portable bundle -> $publishSource"
    # Hashtable splatting binds by parameter name; array splatting with `-OutputDir`
    # as a string literal gets interpreted as a positional argument by publish-
    # source.ps1's first param ($GStreamerRoot), which yields a confusing "GStreamer
    # install not found at '-OutputDir'" error. Hashtable form sidesteps the
    # ambiguity entirely.
    $sourcePublishArgs = @{ OutputDir = $publishSource }
    if ($SkipFrontend)  { $sourcePublishArgs.SkipFrontend  = $true }
    if ($SkipSelfCheck) { $sourcePublishArgs.SkipSelfCheck = $true }
    & (Join-Path $PSScriptRoot 'publish-source.ps1') @sourcePublishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "publish-source.ps1 failed (exit code $LASTEXITCODE)."
    }
} else {
    Write-Step "Skipping Source.Host portable bundle (-SkipSourceBundle)"
}
if (-not (Test-Path (Join-Path $publishSource 'Source.Host.exe'))) {
    throw "Expected $publishSource\Source.Host.exe to exist after publish-source.ps1. Re-run without -SkipSourceBundle."
}

# -------------------- 4. Publish the integration-test runner -------------------------

Write-Step "Publish integration-test runner -> $publishRunner"
$testProject = Join-Path $RepoRoot 'tests\RizoCast.Source.IntegrationTests\RizoCast.Source.IntegrationTests.csproj'
& dotnet publish $testProject -c Debug -o $publishRunner --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish of test project failed (exit code $LASTEXITCODE)."
}
# Sanity: confirm the test assembly + at least one xunit adapter landed.
foreach ($expected in @('RizoCast.Source.IntegrationTests.dll', 'xunit.runner.visualstudio.testadapter.dll')) {
    if (-not (Test-Path (Join-Path $publishRunner $expected))) {
        throw "Expected $expected in $publishRunner after dotnet publish. Build configuration mismatch?"
    }
}
# gstreamer-sharp's loose-DLL HintPaths in the csproj copy the three managed bindings
# into the publish dir. Verify all three; missing any of them surfaces as a clear
# "TypeLoadException Gst.Application" the first time the runner constructs a probe.
foreach ($dll in @('gstreamer-sharp.dll','glib-sharp.dll','gio-sharp.dll')) {
    if (-not (Test-Path (Join-Path $publishRunner $dll))) {
        throw "Expected $dll in $publishRunner. The HintPath in the test csproj likely didn't resolve - check libs\ presence."
    }
}

# -------------------- 5. Emit launcher scripts + README ------------------------------

Write-Step "Emit launchers + README"

# Main PS wrapper - copy of tests\run-source-tests.ps1 verbatim. The wrapper itself
# resolves the test csproj/runner via repo-relative paths; we override that with an
# in-bundle flavour by leaving the original intact and using a thin shim instead.
# Actually simpler: emit a wrapper that DOES NOT depend on a repo layout - it knows
# only the bundle relative paths. The original wrapper is for the dev workflow.
$runTestsPs1 = @'
<#
.SYNOPSIS
RizoCast Source integration tests - portable bundle internal launcher.

.DESCRIPTION
Lives at <bundle>\runner\run-tests.ps1 — invoked by the top-level .bat shims
(run-suite.bat / run-targeted.bat → run-targeted-prompts.ps1). Not intended for
direct operator use; the .bat files are the public entry points. Resolves the
bundle's source\ / runner\ / runtime\ siblings via parent-of-$PSScriptRoot.

  -Suite default    Run the full xUnit suite (~70 s, 8 [Fact]s): HTTP-API +
                    State-WS projection + Smoke + AudioOnly + Routing + BurstCapture.
  -Layout <token>   Targeted Configurable_FromEnv run (token is the required
                    run-selector marker; audio shape comes from -SourceChannelCount,
                    not the token — ADR-0057 (i)). Reads -Preset, -Duration*, etc.

Outputs land under <bundle>\runtime\<yyyyMMdd-HHmmss>\.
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
    [int]$MaxAvDriftMs,
    [ValidateSet('default')]
    [string]$Suite,
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# $PSScriptRoot is <bundle>\runner. Parent gives us the bundle root.
$bundleRoot = Split-Path -Parent $PSScriptRoot
$runnerDll = Join-Path $PSScriptRoot 'RizoCast.Source.IntegrationTests.dll'
$sourceExe = Join-Path $bundleRoot 'source\Source.Host.exe'

if (-not (Test-Path $runnerDll)) { throw "Bundle integrity: $runnerDll missing." }
if (-not (Test-Path $sourceExe)) { throw "Bundle integrity: $sourceExe missing." }

# Force the fixture to use the bundled Source.Host so it picks up the bundled
# GStreamer runtime at source\runtime\ rather than walking the operator's PATH.
$env:RIZOCAST_IT_BINARY = $sourceExe
# Force outputs into the bundle's runtime\ directory unless explicitly overridden.
if (-not $OutputDir) { $OutputDir = Join-Path $bundleRoot 'runtime' }

$envSnapshot = @{
    'RIZOCAST_IT_LAYOUT'             = $env:RIZOCAST_IT_LAYOUT
    'RIZOCAST_IT_PRESET'             = $env:RIZOCAST_IT_PRESET
    'RIZOCAST_IT_SOURCE_CHANNELS'    = $env:RIZOCAST_IT_SOURCE_CHANNELS
    'RIZOCAST_IT_DURATION_SEC'       = $env:RIZOCAST_IT_DURATION_SEC
    'RIZOCAST_IT_BURST_INTERVAL_SEC' = $env:RIZOCAST_IT_BURST_INTERVAL_SEC
    'RIZOCAST_IT_OUTPUT'             = $env:RIZOCAST_IT_OUTPUT
    'RIZOCAST_IT_MAX_DRIFT_MS'       = $env:RIZOCAST_IT_MAX_DRIFT_MS
}

try {
    $env:RIZOCAST_IT_OUTPUT = $OutputDir

    if ($Suite -eq 'default') {
        Write-Host "==> Default suite (HTTP-API + State-WS + Smoke + AudioOnly + Routing + BurstCapture)" -ForegroundColor Cyan
        Write-Host "    Output -> $OutputDir"
        & dotnet test $runnerDll --no-build --logger "console;verbosity=normal"
        $exit = $LASTEXITCODE
    }
    elseif ($Layout) {
        if ($DurationMinutes -and $DurationSeconds) {
            throw "Specify exactly one of -DurationSeconds or -DurationMinutes."
        }
        $finalDurationSec = if ($DurationMinutes) { $DurationMinutes * 60 } elseif ($DurationSeconds) { $DurationSeconds } else { 5 }

        $env:RIZOCAST_IT_LAYOUT             = $Layout
        $env:RIZOCAST_IT_PRESET             = $Preset
        $env:RIZOCAST_IT_SOURCE_CHANNELS    = "$SourceChannelCount"
        $env:RIZOCAST_IT_DURATION_SEC       = "$finalDurationSec"
        $env:RIZOCAST_IT_BURST_INTERVAL_SEC = "$BurstIntervalSec"
        if ($PSBoundParameters.ContainsKey('MaxAvDriftMs')) {
            $env:RIZOCAST_IT_MAX_DRIFT_MS = "$MaxAvDriftMs"
        }

        Write-Host "==> Targeted case:" -ForegroundColor Cyan
        Write-Host "    Layout=$Layout  Preset=$Preset  SourceChannels=$SourceChannelCount"
        Write-Host "    Duration=${finalDurationSec}s  BurstInterval=${BurstIntervalSec}s"
        Write-Host "    Output -> $OutputDir"
        if ($PSBoundParameters.ContainsKey('MaxAvDriftMs')) {
            Write-Host "    MaxAvDriftMs=$MaxAvDriftMs (pass/fail threshold)"
        } else {
            Write-Host "    MaxAvDriftMs=unset (data collection only)"
        }

        & dotnet test $runnerDll --no-build --logger "console;verbosity=normal" --filter "FullyQualifiedName~Configurable_FromEnv"
        $exit = $LASTEXITCODE
    }
    else {
        throw "Specify either -Suite default or -Layout <token>. Get-Help .\run-tests.ps1 -Detailed for usage."
    }

    if ($exit -ne 0) {
        Write-Host ""
        Write-Host "Test run FAILED (exit code $exit). See logs in $OutputDir." -ForegroundColor Red
        exit $exit
    }
    Write-Host ""
    Write-Host "Test run succeeded. Results in $OutputDir." -ForegroundColor Green
}
finally {
    foreach ($key in $envSnapshot.Keys) {
        [Environment]::SetEnvironmentVariable($key, $envSnapshot[$key])
    }
}
'@
# Write run-tests.ps1 into runner/ (the internal launcher; .bat shims at the bundle
# root are the public entry points). Operators only see .bat files at the top level
# — avoids the "which file do I double-click?" confusion.
[System.IO.File]::WriteAllText((Join-Path $publishRunner 'run-tests.ps1'), $runTestsPs1, [System.Text.UTF8Encoding]::new($false))

# Convenience .bat launchers at the bundle root. CRLF for cmd.exe compatibility
# (project-cmd-crlf-encoding rule). Both bats invoke .ps1 files in runner/, with
# a pwsh-with-powershell-fallback prelude: prefer pwsh (PowerShell 7+, faster
# startup, modern parser) but fall back to powershell.exe (Windows PowerShell
# 5.1, present by default on every Windows 10/11) when pwsh isn't on PATH.
# Without the fallback operators without PS 7 installed see "'pwsh' is not
# recognized" and the bundle appears broken.
$runSuiteBatLines = @(
    '@echo off',
    'where /q pwsh.exe',
    'if %ERRORLEVEL%==0 (',
    '  pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0runner\run-tests.ps1" -Suite default %*',
    ') else (',
    '  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0runner\run-tests.ps1" -Suite default %*',
    ')'
)
[System.IO.File]::WriteAllText(
    (Join-Path $publishTests 'run-suite.bat'),
    (($runSuiteBatLines -join "`r`n") + "`r`n"),
    [System.Text.Encoding]::ASCII)

# run-targeted.bat is a thin shim — the interactive prompting happens in
# runner\run-targeted-prompts.ps1 (which then chains to runner\run-tests.ps1).
$runTargetedBatLines = @(
    '@echo off',
    'where /q pwsh.exe',
    'if %ERRORLEVEL%==0 (',
    '  pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0runner\run-targeted-prompts.ps1"',
    ') else (',
    '  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0runner\run-targeted-prompts.ps1"',
    ')'
)
[System.IO.File]::WriteAllText(
    (Join-Path $publishTests 'run-targeted.bat'),
    (($runTargetedBatLines -join "`r`n") + "`r`n"),
    [System.Text.Encoding]::ASCII)

$runTargetedPromptsLines = @(
    '# Interactive prompt-driven launcher for a single targeted test run. Wraps',
    '# run-tests.ps1 with Read-Host prompts so operators can run measurements without',
    '# remembering parameter names. For non-interactive use call run-tests.ps1 directly.',
    'param()',
    '$ErrorActionPreference = ''Stop''',
    'Set-StrictMode -Version Latest',
    '',
    'Write-Host "" ',
    'Write-Host "RizoCast Source integration tests - targeted run" -ForegroundColor Cyan',
    'Write-Host "Press Enter on prompts ending with [default] to use the bracketed value." -ForegroundColor DarkGray',
    'Write-Host "" ',
    '',
    '$layoutChoices = @(''1x2'',''1x4'',''1x8'',''2x4'',''2x8'',''4x4'',''4x8'')',
    'do {',
    '    $layout = Read-Host "Layout - one of $($layoutChoices -join '', '') [1x2]"',
    '    if ([string]::IsNullOrWhiteSpace($layout)) { $layout = ''1x2'' }',
    '} while ($layoutChoices -notcontains $layout)',
    '',
    '$preset = Read-Host "Preset - h264-aac or av1-opus [h264-aac]"',
    'if ([string]::IsNullOrWhiteSpace($preset)) { $preset = ''h264-aac'' }',
    '',
    '$src = Read-Host "Source channel count (1..8) [2]"',
    'if ([string]::IsNullOrWhiteSpace($src)) { $src = ''2'' }',
    '',
    '$durSec = Read-Host "Duration seconds [5]"',
    'if ([string]::IsNullOrWhiteSpace($durSec)) { $durSec = ''5'' }',
    '',
    '$burst = Read-Host "Burst interval seconds (0 = no bursts) [0]"',
    'if ([string]::IsNullOrWhiteSpace($burst)) { $burst = ''0'' }',
    '',
    'Write-Host "" ',
    'Write-Host "Running: -Layout $layout -Preset $preset -SourceChannelCount $src -DurationSeconds $durSec -BurstIntervalSec $burst" -ForegroundColor Cyan',
    'Write-Host "" ',
    '',
    '& (Join-Path $PSScriptRoot ''run-tests.ps1'') -Layout $layout -Preset $preset -SourceChannelCount ([int]$src) -DurationSeconds ([int]$durSec) -BurstIntervalSec ([int]$burst)',
    '',
    'Write-Host "" ',
    'Write-Host "Press any key to close..." -ForegroundColor DarkGray',
    '[void][System.Console]::ReadKey($true)'
)
[System.IO.File]::WriteAllText(
    (Join-Path $publishRunner 'run-targeted-prompts.ps1'),
    (($runTargetedPromptsLines -join "`r`n") + "`r`n"),
    [System.Text.UTF8Encoding]::new($false))

$readme = @"
RizoCast Source integration tests - portable bundle
====================================================

Quick start (double-click one of two .bat files at the bundle root):

  run-suite.bat       Run default suite (~70 s, 8 [Fact]s): HTTP-API + State-WS +
                      Smoke + AudioOnly + Routing + BurstCapture (ADR-0057 split-pool /
                      ADR-0058 audio-only contract)
  run-targeted.bat    Interactive targeted run for one configuration
                      (prompts for Layout / Preset / Duration / BurstInterval;
                      Layout is a run-selector marker, audio shape = channel count)

Advanced (PowerShell, all parameters at once):

  pwsh runner\run-tests.ps1 -Layout 1x2 -Preset h264-aac \`
                            -DurationMinutes 60 -BurstIntervalSec 10

Layout:
  source\               Source.Host portable bundle (binary + curated GStreamer
                        runtime including etc/fonts for clockoverlay/textoverlay)
  runner\               Test runner assemblies + xunit adapter + .ps1 launchers
                        (run-tests.ps1, run-targeted-prompts.ps1) that the
                        top-level .bat shims invoke under the hood
  runtime\              Test run outputs (one timestamped subfolder per run)
  run-suite.bat         Public entry point: default suite
  run-targeted.bat      Public entry point: interactive targeted run

Prerequisites on target machine:
  - .NET 10 SDK (the dotnet test command needs the SDK, not just the runtime).
  - PowerShell 5.1 or pwsh 7+ for the launcher scripts.
  - No system-wide GStreamer install required. The bundle's source\runtime\
    folder is the canonical GStreamer runtime that BOTH Source.Host AND the test
    runner consume.

Outputs:
  Each run creates runtime\<yyyyMMdd-HHmmss>\<testName>\:
    source.config.json     - exact SourceConfig used by the test
    host-stdout.log        - Source.Host subprocess stdout (line-buffered)
    host-stderr.log        - Source.Host subprocess stderr
    logs\logs-*.log        - Source.Host's own JSON-Lines logs
    logs\rtsp\runtime-*.log - per-RTSP-session log files
    hardware-map.json      - hardware-detection bootstrap output
    bursts.jsonl           - per-burst PTS + wall-clock metadata (burst tests only)
    burst-NNNN.bmp         - captured frames at burst times (burst tests only)

For the field rules behind the test mode (routing tones plan, burst design, etc.),
see plans\keen-puzzling-hollerith.md in the source repo, or the in-bundle test
descriptions exposed by:
  dotnet test runner\RizoCast.Source.IntegrationTests.dll --list-tests
"@
[System.IO.File]::WriteAllText((Join-Path $publishTests 'README.txt'), $readme, [System.Text.UTF8Encoding]::new($false))

# -------------------- 6. Summary -----------------------------------------------------

Write-Step "Summary"
$totalSize = [math]::Round(((Get-ChildItem $publishTests -Recurse | Where-Object { -not $_.PSIsContainer } | Measure-Object Length -Sum).Sum / 1MB), 1)
$fileCount = (Get-ChildItem $publishTests -Recurse -File).Count
Write-Host "  Output: $publishTests"
Write-Host "  Size:   $totalSize MB ($fileCount files)"
Write-Host "  Launch: $(Join-Path $publishTests 'run-suite.bat')"
Write-Host ""
Write-Host "Done." -ForegroundColor Green
