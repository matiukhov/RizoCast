# DASH-stall investigation playbook

Operational checklist for reproducing and diagnosing the 2026-05-25 LL-DASH 33-second
simultaneous-rep write stall (audio playback freeze after ≈ 1 h 37 min). Mirrors the
diagnostic code added in plan `zippy-watching-hartmanis.md`.

Audience: operator running RizoCast Receiver on the test machine. Steps reference
Windows commands (PowerShell unless noted) — adjust paths for the actual bundle root.

## Before the run

Establish a clean baseline so post-run data is interpretable.

1. **Bundle paths.** Note the receiver bundle root (e.g. `D:\RizoCast\receiver\`). Three
   paths matter for this playbook:
   - `<root>\wwwroot\dash\` — DASH segment output (probed by sentinel).
   - `<root>\wwwroot\recordings\` — recording MKV (independent branch baseline).
   - `<root>\data\logs\` — JSON-Lines + GStreamer debug logs.

2. **Disk performance baseline.** Get a pre-run snapshot so a degradation during the
   run is visible.
   ```powershell
   winsat disk -drive D
   Get-MpComputerStatus | Select-Object AntivirusEnabled, RealTimeProtectionEnabled, AMServiceEnabled, NISEnabled
   ```
   Record the `winsat` "Disk Sequential 64.0 Write" MB/s and the Defender enable flags.

3. **Defender on-write scan exclusion (control experiment, OPTIONAL).** Skip this for
   the first overnight run — we want to see whether stall reproduces in the
   default-Defender configuration. For a follow-up run designed to *eliminate* Defender
   as a hypothesis, run as Administrator:
   ```powershell
   Add-MpPreference -ExclusionPath "D:\RizoCast\receiver\wwwroot\dash"
   Add-MpPreference -ExclusionProcess "Receiver.Host.exe"
   ```
   Document this in the per-run notes — without the run-pair you cannot attribute the
   difference.

4. **Background disk-load probe.** Start a side `Get-Counter` collector that samples
   physical-disk write latency every 1 s. Output to CSV under the evidence directory
   so it can be cross-referenced with `dash-write-slow` / `disk-sentinel-*` events by
   timestamp.
   ```powershell
   $evidence = "D:\RizoCast\evidence\dash-stall-$(Get-Date -Format yyyyMMdd-HHmm)"
   New-Item -ItemType Directory -Force -Path $evidence
   Start-Job -Name diskcounter -ScriptBlock {
       param($outPath)
       Get-Counter -Counter '\PhysicalDisk(*)\Avg. Disk sec/Write','\PhysicalDisk(*)\Disk Write Bytes/sec' `
           -SampleInterval 1 -MaxSamples ([int]::MaxValue) |
           Export-Counter -Path "$outPath\disk-counter.blg" -Force
   } -ArgumentList $evidence
   ```
   Stop the job after the run with `Stop-Job -Name diskcounter; Remove-Job -Name diskcounter`.
   `scripts/long-run-receiver.ps1` (stage 6) wraps this — only do it manually if
   running ad-hoc.

5. **Disable system sleep / hibernation** for the duration of the test:
   `powercfg /change standby-timeout-ac 0 ; powercfg /change hibernate-timeout-ac 0`.
   Lid-close on laptops: `powercfg /setacvalueindex SCHEME_CURRENT SUB_BUTTONS LIDACTION 0 ; powercfg /S SCHEME_CURRENT`.

## During the run

The receiver self-instruments via the probes added in `zippy-watching-hartmanis.md`.
At steady state the logs should be quiet — no `dash-write-slow`, no `dash-fragment-gap`,
no `disk-sentinel-slow`. The `dash-heartbeat` Information line per rep every ~10 s and
`dash-rep-rates` per rep every ~60 s are expected steady-state cadence.

If you watch the terminal live, you can spot the freeze the moment any of these fire:
- `dash-write-slow` / `dash-write-stall` — single-chunk write took ≥100 ms / ≥1000 ms.
- `dash-finalize-slow` — fragment-finalize `Flush` took ≥200 ms.
- `dash-fragment-gap` — wall-clock gap between two consecutive finalizes on one rep
  is ≥2× nominal fragment duration (warn) or ≥5× (error).
- `dash-rep-drift` — inter-rep segment count difference ≥2 (warn) / ≥10 (error).
- `disk-sentinel-slow` / `disk-sentinel-stall` — independent 4 KB write took ≥50 ms /
  ≥1000 ms.

Capture the wall-clock of any of these events — the post-run analysis uses it.

## After the run (or after a freeze)

Collect both the structured + ad-hoc evidence below into the per-run evidence directory.

### 1. Application JSON-Lines log

`<root>\data\logs\logs-*.log` — the file whose name matches the host start timestamp.
This is the primary evidence source. Filter via PowerShell:

```powershell
$log = Get-ChildItem "<root>\data\logs\logs-*.log" | Sort-Object LastWriteTime | Select-Object -Last 1
Get-Content $log.FullName | ConvertFrom-Json | Where-Object {
    $_.eventId -in @(7510,7511,7620,7621,7622,7623,7624,7625,7701,7702)
} | Sort-Object ts | ConvertTo-Csv -NoTypeInformation | Out-File "$evidence\diag-events.csv"
```

### 2. HTTP access log (404 storm signature)

The 33-second stall on 2026-05-25 manifested upstream as a sustained 404-storm from
dash.js. Count 404 responses per minute per representation:

```powershell
Get-Content $log.FullName | ConvertFrom-Json | Where-Object {
    $_.category -eq "Microsoft.AspNetCore.Hosting.Diagnostics" -and $_.message -match "- 404 "
} | ForEach-Object {
    [PSCustomObject]@{
        ts = $_.ts.Substring(0,16)
        rep = if ($_.message -match '/dash/[^/]+/(a\d+|v\d+)/') { $Matches[1] } else { '?' }
    }
} | Group-Object ts,rep | Select-Object Name, Count |
    Sort-Object Name | Export-Csv "$evidence\404-rate.csv" -NoTypeInformation
```

### 3. Disk counter trace

```powershell
Import-Counter "$evidence\disk-counter.blg" |
    Select-Object Timestamp, @{n='ms';e={[math]::Round($_.CounterSamples[0].CookedValue*1000,1)}} |
    Where-Object { $_.ms -gt 50 } | Export-Csv "$evidence\disk-slow.csv" -NoTypeInformation
```

### 4. Event Viewer — Defender + System

Run **after** the freeze (and within 7 days, before logs roll):

```powershell
# Defender scans / signature updates near the freeze window
Get-WinEvent -LogName "Microsoft-Windows-Windows Defender/Operational" -MaxEvents 200 |
    Where-Object { $_.TimeCreated -gt (Get-Date).AddHours(-12) } |
    Export-Csv "$evidence\defender-events.csv" -NoTypeInformation

# System log: disk + filter-driver warnings
Get-WinEvent -LogName System -MaxEvents 500 |
    Where-Object { $_.TimeCreated -gt (Get-Date).AddHours(-12) -and $_.Id -in @(7,51,153,129) } |
    Export-Csv "$evidence\system-disk.csv" -NoTypeInformation

# .NET runtime + GC application-log warnings
Get-WinEvent -LogName Application -MaxEvents 500 |
    Where-Object { $_.TimeCreated -gt (Get-Date).AddHours(-12) -and $_.ProviderName -match "\.NET" } |
    Export-Csv "$evidence\dotnet-events.csv" -NoTypeInformation
```

Event IDs of interest in **System**:
- **7** — bad-block.
- **51** — disk I/O error during paging.
- **153** — surprise removal / IOCTL failure.
- **129** — reset to disk during operation.

### 5. GStreamer debug log

`<root>\data\logs\gst-debug-receiver-*.log` — matches the same start timestamp. With
the bumped preset (`cmafmux:5,appsink:4,queue:3,queue_dataflow:3`) it will be ~3–4 GB
over an 8h run. **Do not** open the whole file in an editor; grep for the freeze
window:

```powershell
# Replace 11:48:06 / 11:48:39 with the actual freeze window from diag-events.csv.
Select-String -Path "<root>\data\logs\gst-debug-receiver-*.log" -Pattern "11:48:0[6-9]|11:48:[1-3]\d|11:48:4[0-2]" -SimpleMatch:$false |
    Out-File "$evidence\gst-debug-stall-window.log"
```

### 6. Media artifact sanity check (ffprobe)

Confirms whether RTSP ingest was healthy during the freeze (recording-branch ground
truth). The 2026-05-25 case had the recording flowing through the stall window — that
is the signal that RTSP/cmafmux upstream was fine and the stall was strictly in the
DASH write path.

```powershell
$rec = Get-ChildItem "<root>\wwwroot\recordings\recording-*.mkv" | Sort-Object LastWriteTime | Select-Object -Last 1
ffprobe -v error -select_streams a -show_packets -read_intervals "5790%+50" $rec.FullName |
    Select-String "^pts_time=" | Out-File "$evidence\recording-audio-pts.txt"
ffprobe -v error -select_streams v -show_packets -read_intervals "5790%+50" $rec.FullName |
    Select-String "^pts_time=" | Out-File "$evidence\recording-video-pts.txt"
```
Compute first-difference gaps between consecutive `pts_time` values; flag anything
>30 ms (audio) or >100 ms (video) as a real RTSP-side gap. No gaps = supply was clean,
stall was downstream of `tee` in the DASH branch alone.

Also count totals to compute the final inter-rep drift snapshot:
```powershell
(Get-ChildItem "<root>\wwwroot\dash\runtime-*\0*\v0" -Filter *.m4s -Recurse).Count
(Get-ChildItem "<root>\wwwroot\dash\runtime-*\0*\a0" -Filter *.m4s -Recurse).Count
```

### 7. MPD snapshot

`<root>\wwwroot\dash\<sessionId>\manifest.mpd` — copy into the evidence directory.
Useful as a frozen reference for `availabilityStartTime`, `publishTime`,
`timeShiftBufferDepth`, and the segment counts implied by `startNumber + Timeline length`.

## What to report

A useful incident write-up has, at minimum:
- The wall-clock window of the freeze (start + duration), derived from
  `dash-fragment-gap` / `disk-sentinel-stall` event timestamps in `diag-events.csv`.
- Whether `disk-sentinel-stall` fired (yes ⇒ FS/OS hypothesis, no ⇒ DASH-specific).
- Whether the recording MKV has any audio/video PTS gaps in the same window (yes ⇒
  problem upstream of `tee`, no ⇒ problem in DASH branch alone).
- Any Defender scan or System disk-error event whose timestamp brackets the freeze.
- Final inter-rep segment drift (count of v0 m4s vs a0 m4s).
- Whether `dash-rep-rates` Information lines show the audio rep underrunning the
  video rep before the freeze (gradual lead-up vs. abrupt stall).

Drop the captured artifacts in a local (gitignored) evidence bundle directory
and reference it from the master-tracker blocker entry.
