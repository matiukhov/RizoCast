<#
.SYNOPSIS
    Drives an overnight LL-DASH soak test against the RizoCast Receiver portable bundle
    and produces a self-contained evidence directory.

.DESCRIPTION
    Companion to docs/ops/dash-stall-investigation.md (plan zippy-watching-hartmanis.md,
    2026-05-25). Records pre-run state, holds a long-poll connection against the MPD to
    keep "a client" attached, sleeps for -DurationHours, then stops the receiver and
    parses the JSON-Lines log into a REPORT.md.

    Diagnostic-only - does not modify the receiver config or any source-side state.

.PARAMETER ReceiverBundle
    Path to the Receiver portable bundle root (the folder containing Receiver.Host.exe).

.PARAMETER DurationHours
    Soak duration. Default 8.

.PARAMETER SkipReceiverLaunch
    When set, assumes Receiver.Host.exe is already running and only runs the keep-alive +
    log harvest + report. Useful when you want to attach to a Service-mode receiver.

.PARAMETER EvidenceRoot
    Where to drop the timestamped per-run directory. Default: a sibling 'evidence/'
    next to this script.

.EXAMPLE
    pwsh scripts/long-run-receiver.ps1 -ReceiverBundle "D:\RizoCast\receiver" -DurationHours 8

.NOTES
    Requires: PowerShell 7+, ffprobe in PATH (for the recording-MKV sanity check).
    Run from any cwd - paths are resolved relative to -ReceiverBundle.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ReceiverBundle,
    [int] $DurationHours = 8,
    [switch] $SkipReceiverLaunch,
    [string] $EvidenceRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not (Test-Path $ReceiverBundle)) {
    throw "ReceiverBundle '$ReceiverBundle' not found."
}
$ReceiverBundle = (Resolve-Path $ReceiverBundle).Path
$exePath        = Join-Path $ReceiverBundle 'Receiver.Host.exe'
$logsDir        = Join-Path $ReceiverBundle 'data\logs'
$dashRoot       = Join-Path $ReceiverBundle 'wwwroot\dash'
$recordingsRoot = Join-Path $ReceiverBundle 'wwwroot\recordings'

if (-not $SkipReceiverLaunch -and -not (Test-Path $exePath)) {
    throw "Receiver.Host.exe not at '$exePath'."
}

# Evidence directory anchored on a UTC timestamp so concurrent runs don't collide.
if (-not $EvidenceRoot) {
    $EvidenceRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'evidence'
}
$stamp     = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmm')
$evidence  = Join-Path $EvidenceRoot "dash-stall-$stamp"
New-Item -ItemType Directory -Force -Path $evidence | Out-Null
Write-Host "[long-run] evidence -> $evidence"

# ---------- Pre-run snapshot ----------
$preRun = [PSCustomObject]@{
    timestampUtc      = (Get-Date).ToUniversalTime().ToString('o')
    bundle            = $ReceiverBundle
    durationHours     = $DurationHours
    hostname          = $env:COMPUTERNAME
    powerShellVersion = $PSVersionTable.PSVersion.ToString()
    freeRamMB         = [math]::Round((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1024, 0)
    defender          = $null
    diskWinsat        = $null
}
try {
    $preRun.defender = Get-MpComputerStatus |
        Select-Object AntivirusEnabled, RealTimeProtectionEnabled, AMServiceEnabled, NISEnabled,
                      AntispywareSignatureLastUpdated, QuickScanStartTime, FullScanStartTime
} catch {
    # Get-MpComputerStatus requires Defender - non-fatal if missing.
    Write-Warning "Get-MpComputerStatus failed: $_"
}
try {
    # winsat output is verbose; just stash the raw text - humans can grep for "Sequential 64.0 Write".
    $preRun.diskWinsat = (winsat disk -drive ($dashRoot[0]) 2>&1 | Out-String).Trim()
} catch {
    Write-Warning "winsat disk failed: $_"
}
$preRun | ConvertTo-Json -Depth 6 | Out-File -Encoding utf8 "$evidence\pre-run.json"

# ---------- Disk-counter background job ----------
# Sample physical-disk write latency every 1 s. Output a CSV so it can be joined to
# log timestamps without binary-trace tooling.
#
# Locale gotcha: `Get-Counter -Counter '\PhysicalDisk(*)\Avg. Disk sec/Write'`
# only works on English Windows. On Russian-locale (and other non-English) Windows
# the English-named path resolves to "object/counter not found" and the job fails
# silently in its separate runspace, leaving disk-counter.csv with just the header
# (observed 2026-05-25 overnight test on a Russian Windows host). The fix is to
# translate the English path through the Perflib registry into the local-language
# path before handing it to Get-Counter — the resolver below returns the original
# path on translation failure so the job is best-effort, never fatal.
function Resolve-LocalCounterPath {
    param([Parameter(Mandatory)][string]$EnglishPath)
    try {
        # Perflib stores counter dictionaries as REG_MULTI_SZ string arrays of
        # alternating (id, name) pairs. 009 = en-US (always present); the
        # CurrentLanguage subkey points at the OS UI language equivalent.
        $en = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Perflib\009' -ErrorAction Stop).Counter
        $local = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Perflib\CurrentLanguage' -ErrorAction Stop).Counter
        if (-not $en -or -not $local) { return $EnglishPath }

        $nameToId = @{}
        for ($i = 0; $i -lt $en.Length - 1; $i += 2) {
            # Lower-case the English name for case-insensitive lookup; the
            # registry stores them in display case but Get-Counter accepts any.
            $nameToId[$en[$i + 1].ToLowerInvariant()] = $en[$i]
        }
        $idToLocal = @{}
        for ($i = 0; $i -lt $local.Length - 1; $i += 2) {
            $idToLocal[$local[$i]] = $local[$i + 1]
        }

        # Path shape: \Object(Instance)\Counter — Instance is optional. Translate
        # Object and Counter; the Instance literal (often "*" or "_Total") is
        # untouched because instance names aren't part of the Perflib name table.
        if ($EnglishPath -notmatch '^\\([^(\\]+)(\([^)]*\))?\\(.+)$') {
            return $EnglishPath
        }
        $obj = $Matches[1]; $inst = $Matches[2]; $cnt = $Matches[3]
        $objId = $nameToId[$obj.ToLowerInvariant()]
        $cntId = $nameToId[$cnt.ToLowerInvariant()]
        if (-not $objId -or -not $cntId) { return $EnglishPath }
        $objLocal = $idToLocal[$objId]
        $cntLocal = $idToLocal[$cntId]
        if (-not $objLocal -or -not $cntLocal) { return $EnglishPath }
        return "\$($objLocal)$inst\$($cntLocal)"
    } catch {
        return $EnglishPath
    }
}

$diskCounterCsv = Join-Path $evidence 'disk-counter.csv'
$diskCounterPath = Resolve-LocalCounterPath '\PhysicalDisk(*)\Avg. Disk sec/Write'
Write-Host "[long-run] disk counter path: $diskCounterPath"

# Synchronously probe the resolved path: if it doesn't take a single sample,
# the background job won't either — fail loud here instead of leaving an empty
# CSV behind. The single-sample probe is also a useful smoke for whether the
# physical-disk counter subsystem is enabled at all on this host.
$diskCounterAvailable = $false
try {
    $null = Get-Counter -Counter $diskCounterPath -SampleInterval 1 -MaxSamples 1 -ErrorAction Stop
    $diskCounterAvailable = $true
} catch {
    Write-Warning "Disk-counter probe failed: $_. Skipping background sampler — receiver's built-in disk-sentinel (event 7701/7702) still runs."
}

$diskJob = $null
if ($diskCounterAvailable) {
    $diskJob = Start-Job -Name 'long-run-diskcounter' -ScriptBlock {
        param($outCsv, $counterPath)
        "ts,counter,instance,valueMs" | Out-File -Encoding utf8 $outCsv
        Get-Counter -Counter $counterPath -SampleInterval 1 -Continuous |
            ForEach-Object {
                $ts = $_.Timestamp.ToString('o')
                foreach ($s in $_.CounterSamples) {
                    "$ts,sec/Write,$($s.InstanceName),$([math]::Round($s.CookedValue*1000,3))" |
                        Out-File -Encoding utf8 -Append $outCsv
                }
            }
    } -ArgumentList $diskCounterCsv, $diskCounterPath
} else {
    # Still drop a header-only CSV so downstream tooling that expects the file
    # always exists (and an empty body is "no samples", not "missing data").
    "ts,counter,instance,valueMs" | Out-File -Encoding utf8 $diskCounterCsv
}

# ---------- Launch receiver ----------
$receiverProc = $null
if (-not $SkipReceiverLaunch) {
    $stdoutLog = Join-Path $evidence 'receiver.stdout.log'
    $stderrLog = Join-Path $evidence 'receiver.stderr.log'
    $receiverProc = Start-Process -FilePath $exePath -WorkingDirectory $ReceiverBundle `
        -RedirectStandardOutput $stdoutLog -RedirectStandardError $stderrLog `
        -PassThru -WindowStyle Hidden
    Write-Host "[long-run] Receiver.Host.exe pid=$($receiverProc.Id)"
}

# Wait for the receiver to bind. Poll the health endpoint.
$baseUrl = 'http://127.0.0.1:5080'
$ready = $false
for ($i = 0; $i -lt 30; $i++) {
    try {
        Invoke-RestMethod "$baseUrl/api/health" -TimeoutSec 2 | Out-Null
        $ready = $true; break
    } catch {
        Start-Sleep -Seconds 1
    }
}
if (-not $ready) {
    if ($diskJob) {
        Stop-Job $diskJob -ErrorAction SilentlyContinue
        Remove-Job $diskJob -ErrorAction SilentlyContinue
    }
    if ($receiverProc) { try { Stop-Process -Id $receiverProc.Id -Force } catch {} }
    throw "Receiver did not respond on $baseUrl/api/health within 30 s."
}

# Snapshot the log file the receiver opened - there can be older ones in data/logs/.
# Wait up to ~5 s for the file to appear: the bootstrap hosted service that creates
# the JSON-Lines log can race the /api/health probe — health responds as soon as
# Kestrel is listening, but the per-process log file may not exist yet for a few
# hundred ms. Polling with a short sleep keeps the failure mode informative rather
# than crashing on `$null.FullName` under StrictMode.
$activeLog = $null
for ($i = 0; $i -lt 20; $i++) {
    $activeLog = Get-ChildItem $logsDir -Filter 'logs-*.log' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($activeLog) { break }
    Start-Sleep -Milliseconds 250
}
if (-not $activeLog) {
    if ($diskJob) { Stop-Job $diskJob -ErrorAction SilentlyContinue; Remove-Job $diskJob -ErrorAction SilentlyContinue }
    if ($receiverProc) { try { Stop-Process -Id $receiverProc.Id -Force } catch {} }
    throw "No logs-*.log file appeared in $logsDir within 5 s of /api/health responding — receiver bootstrap did not open the JSON-Lines log."
}
Write-Host "[long-run] active log: $($activeLog.FullName)"

# ---------- POST /api/runtime/start ----------
try {
    Invoke-RestMethod "$baseUrl/api/runtime/start" -Method POST -TimeoutSec 30 | Out-Null
    Write-Host "[long-run] runtime/start OK"
} catch {
    if ($diskJob) {
        Stop-Job $diskJob -ErrorAction SilentlyContinue
        Remove-Job $diskJob -ErrorAction SilentlyContinue
    }
    if ($receiverProc) { try { Stop-Process -Id $receiverProc.Id -Force } catch {} }
    throw "POST /api/runtime/start failed: $_"
}

# ---------- Keep-alive client (simulate a dash.js viewer requesting MPD) ----------
# Fetches manifest.mpd every 30 s. Doesn't actually drive segment fetches - that would
# require a real dash.js / Chrome instance - but it does keep the runtime "warm" and
# replicates the MPD-fetch traffic the server normally sees from at least one client.
$keepAliveJob = Start-Job -Name 'long-run-keepalive' -ScriptBlock {
    param($url)
    while ($true) {
        try {
            Invoke-WebRequest "$url/dash/manifest.mpd" -UseBasicParsing -TimeoutSec 5 | Out-Null
        } catch {
            # Manifest may 404 until first segment is published - silent retry.
        }
        Start-Sleep -Seconds 30
    }
} -ArgumentList $baseUrl

# ---------- Soak ----------
$endsAt = (Get-Date).AddHours($DurationHours)
Write-Host "[long-run] soaking until $endsAt UTC"
while ((Get-Date) -lt $endsAt) {
    Start-Sleep -Seconds 60
    # Heartbeat the operator's screen with the most recent log line ts - proves the
    # script is alive and the log is being written.
    $last = Get-Content $activeLog.FullName -Tail 1 -ErrorAction SilentlyContinue
    if ($last) {
        $obj = $last | ConvertFrom-Json -ErrorAction SilentlyContinue
        if ($obj -and $obj.ts) {
            Write-Host "[long-run] $(Get-Date -Format HH:mm:ss) - last receiver log ts=$($obj.ts)"
        }
    }
}

# ---------- Stop ----------
try {
    Invoke-RestMethod "$baseUrl/api/runtime/stop" -Method POST -TimeoutSec 30 | Out-Null
    Write-Host "[long-run] runtime/stop OK"
} catch {
    Write-Warning "POST /api/runtime/stop failed: $_"
}

Stop-Job $keepAliveJob -ErrorAction SilentlyContinue
Remove-Job $keepAliveJob -ErrorAction SilentlyContinue

# Give the receiver up to 30 s to finalize MKV + MPD + close FileStreams cleanly.
Start-Sleep -Seconds 30

if ($receiverProc -and -not $SkipReceiverLaunch) {
    try { Stop-Process -Id $receiverProc.Id -Force } catch {}
}

if ($diskJob) {
    Stop-Job $diskJob -ErrorAction SilentlyContinue
    Remove-Job $diskJob -ErrorAction SilentlyContinue
}

# ---------- Parse logs ----------
Write-Host "[long-run] parsing logs..."
$diagEventIds = 7510,7511,7620,7621,7622,7623,7624,7625,7700,7701,7702
$diagCsv      = Join-Path $evidence 'diag-events.csv'
$rate404Csv   = Join-Path $evidence '404-rate-per-min.csv'
$summaryMd    = Join-Path $evidence 'REPORT.md'

# Stream-parse the JSON-Lines log: file may be hundreds of MB.
#
# Notes:
#   * Iterate via [System.IO.File]::ReadLines (a streaming IEnumerable<string>)
#     in a native `foreach` rather than `Get-Content | ForEach-Object`.
#     PowerShell 5.1's `Get-Content -ReadCount 0` sends the WHOLE file as a
#     single Object[] in one pipeline emission — ForEach-Object then runs once
#     with $_ = Object[], ConvertFrom-Json returns an ARRAY of objects, and
#     `[int]$obj.eventId` blows up with "Object[] → Int32" (observed
#     2026-05-26 in the overnight test). Default Get-Content (no -ReadCount)
#     would stream line-by-line but is slow in PS 5.1 because of per-line
#     PSObject wrapping; the .NET reader is faster AND avoids the pipeline
#     foot-gun.
#   * Property access goes through a small `Read-JsonProp` helper that
#     tolerates StrictMode Latest's "property not found" exceptions — some log
#     lines (e.g. ASP.NET startup banners) don't carry every field this script
#     looks for.
function Read-JsonProp {
    param([object]$Obj, [string]$Name)
    # Strict-mode safe lookup. $Obj.PSObject.Properties.Match($Name) returns
    # an empty collection for missing names instead of throwing.
    if ($null -eq $Obj) { return $null }
    $match = $Obj.PSObject.Properties.Match($Name)
    if ($match.Count -eq 0) { return $null }
    return $Obj.$Name
}

$diagRows = New-Object System.Collections.Generic.List[object]
$nf404    = @{}  # key "ts(min)<GS>rep" -> count
$lastTs   = $null
$firstTs  = $null
$totalLines = 0

foreach ($line in [System.IO.File]::ReadLines($activeLog.FullName)) {
    $totalLines++
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    try {
        $obj = $line | ConvertFrom-Json -ErrorAction Stop
    } catch {
        # Lines that aren't valid JSON (mid-write truncation tail, ASCII banner
        # lines from some hosted-services packages) are silently skipped — they
        # don't carry diagnostic events.
        continue
    }

    $ts = Read-JsonProp $obj 'ts'
    if (-not $firstTs -and $ts) { $firstTs = $ts }
    if ($ts) { $lastTs = $ts }

    $eventId = Read-JsonProp $obj 'eventId'
    if ($null -ne $eventId) {
        # Some categories emit eventId as int, some as string-quoted int —
        # normalise via TryParse so the `-contains` check works either way.
        [int]$evIdInt = 0
        if ([int]::TryParse([string]$eventId, [ref]$evIdInt) -and ($diagEventIds -contains $evIdInt)) {
            $diagRows.Add([PSCustomObject]@{
                ts      = $ts
                eventId = $evIdInt
                level   = Read-JsonProp $obj 'level'
                message = Read-JsonProp $obj 'message'
            })
        }
    }

    $category = Read-JsonProp $obj 'category'
    $message  = Read-JsonProp $obj 'message'
    if ($category -eq 'Microsoft.AspNetCore.Hosting.Diagnostics' -and $message -and ($message -match '- 404 ')) {
        $rep = if ($message -match '/dash/[^/]+/(a\d+|v\d+)/') { $Matches[1] } else { '?' }
        # Use char-29 (GS, group separator) as the dict-key delimiter to avoid PowerShell
        # 5.1's parser confusing a literal '|' in an interpolated string with the pipeline
        # operator (observed 2026-05-25 with the obvious-looking "$($obj.ts)|$rep" form).
        if ($ts -and $ts.Length -ge 16) {
            $tsKey = $ts.Substring(0, 16)
            $key   = '{0}{1}{2}' -f $tsKey, [char]29, $rep
            if (-not $nf404.ContainsKey($key)) { $nf404[$key] = 0 }
            $nf404[$key]++
        }
    }
}

$diagRows | Export-Csv -NoTypeInformation -Encoding utf8 $diagCsv
$nf404.GetEnumerator() | ForEach-Object {
    $parts = $_.Name -split ([regex]::Escape([string][char]29))
    [PSCustomObject]@{ ts = $parts[0]; rep = $parts[1]; count = $_.Value }
} | Sort-Object ts, rep | Export-Csv -NoTypeInformation -Encoding utf8 $rate404Csv

# ---------- Disk + dash segment counts ----------
$sessionDirs = Get-ChildItem $dashRoot -Directory -Filter 'runtime-*' -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending
$lastSession = $sessionDirs | Select-Object -First 1
$segCounts = [ordered]@{}
if ($lastSession) {
    foreach ($rep in 'v0','a0') {
        $segCounts[$rep] = (Get-ChildItem -Path $lastSession.FullName -Filter "$rep" -Directory -Recurse |
            Get-ChildItem -Filter '*.m4s' -ErrorAction SilentlyContinue).Count
    }
}

# ---------- Recording ffprobe sanity ----------
$recording = Get-ChildItem $recordingsRoot -Filter 'recording-*.mkv' -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
$recordingProbe = $null
if ($recording -and (Get-Command ffprobe -ErrorAction SilentlyContinue)) {
    $recordingProbe = & ffprobe -v error -show_format -show_streams -of json $recording.FullName | Out-String
    $recordingProbe | Out-File -Encoding utf8 "$evidence\recording-ffprobe.json"
}

# ---------- REPORT.md ----------
$driftEvents     = $diagRows | Where-Object { $_.eventId -in 7510 }
$gapEvents       = $diagRows | Where-Object { $_.eventId -eq 7623 }
$writeSlowEvents = $diagRows | Where-Object { $_.eventId -in 7620,7621 }
$finalizeSlow    = $diagRows | Where-Object { $_.eventId -eq 7622 }
$sentinelEvents  = $diagRows | Where-Object { $_.eventId -in 7701,7702 }
$rateRows        = $diagRows | Where-Object { $_.eventId -eq 7511 }

$drift = 'n/a'
if ($segCounts.ContainsKey('v0') -and $segCounts.ContainsKey('a0')) {
    $drift = "$([math]::Abs($segCounts['v0'] - $segCounts['a0'])) (v0=$($segCounts['v0']), a0=$($segCounts['a0']))"
}

$report = @"
# Long-run report - $stamp

## Run parameters
- Bundle: $ReceiverBundle
- Duration: $DurationHours h
- Log first ts: $firstTs
- Log last ts:  $lastTs
- Total log lines: $totalLines

## Diagnostic event counts
| Event | Count |
| --- | --- |
| dash-rep-drift (7510) | $($driftEvents.Count) |
| dash-write-slow (7620) | $(@($writeSlowEvents | Where-Object { $_.eventId -eq 7620 }).Count) |
| dash-write-stall (7621) | $(@($writeSlowEvents | Where-Object { $_.eventId -eq 7621 }).Count) |
| dash-finalize-slow (7622) | $($finalizeSlow.Count) |
| dash-fragment-gap (7623) | $($gapEvents.Count) |
| disk-sentinel-slow (7701) | $(@($sentinelEvents | Where-Object { $_.eventId -eq 7701 }).Count) |
| disk-sentinel-stall (7702) | $(@($sentinelEvents | Where-Object { $_.eventId -eq 7702 }).Count) |
| dash-rep-rates (7511, info) | $($rateRows.Count) |

## Final inter-rep drift (v0 vs a0 m4s files on disk)
$drift

## First freeze candidate (earliest fragment-gap or write-stall)
"@

$firstStall = $diagRows | Where-Object { $_.eventId -in 7621,7623,7702 } | Sort-Object ts | Select-Object -First 1
if ($firstStall) {
    $report += "`n- ts: $($firstStall.ts)`n- event: $($firstStall.eventId) ($($firstStall.level))`n- message: $($firstStall.message)`n"
} else {
    $report += "`n- (no stall events recorded - clean run)`n"
}

$report += @"

## Files in this directory
- pre-run.json - host + Defender + winsat snapshot
- receiver.stdout.log / receiver.stderr.log - receiver process output (if launched here)
- disk-counter.csv - physical-disk write-latency trace (1 Hz)
- diag-events.csv - all diagnostic events from logs-*.log (event IDs $($diagEventIds -join ','))
- 404-rate-per-min.csv - Kestrel 404 responses bucketed per minute + rep
- recording-ffprobe.json - final MKV streams + format
- REPORT.md - this file

## Next steps
Cross-reference REPORT.md with docs/ops/dash-stall-investigation.md §"After the run"
for Event Viewer queries (Defender, System disk warnings, .NET exceptions). Add an
entry under the matching blocker line in docs/master-tracker.md.
"@

$report | Out-File -Encoding utf8 $summaryMd

Write-Host "[long-run] done. REPORT.md at $summaryMd"
