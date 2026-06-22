# 0018. Capture format nullable + auto-seed config from hardware map

- Date: 2026-05-15
- Status: Accepted
- Related: [ADR-0010](0010-no-config-validation-trust-operator.md) (no save-time validation), [ADR-0017](0017-hardware-map-schema-versioning.md) (hardware-map schema), [contracts.md](../contracts.md), [hardware-detection.md](../hardware-detection.md).

## Context

`SourceConfigDefaults.FirstRun()` previously seeded `capture.video.format` with the
hardcoded placeholder `1920×1080 @ 30000/1001 NV12 8-bit` and `capture.audio.format` with
`48000 / 2ch / S16LE`. The XML-doc justified this as "generic 1080p30 placeholder, not
validated; runtime preflight will fail with `capture_open_failed` if the chosen device
cannot honour it."

In practice the placeholder was actively harmful:

- **No real Windows webcam emits `30000/1001` framerate.** MediaFoundation cameras
  enumerate exact `30/1` modes. mfvideosrc's `gst_base_src_loop` saw the capsfilter
  pin `framerate=30000/1001`, couldn't negotiate, posted `streaming stopped, reason
  not-negotiated (-4)`, and the producer pipeline failed PAUSED→PLAYING. RTSP clients
  saw a flat connect+drop loop.
- **The UI's `<select>` for "Video profile"** showed the device's actual formats but its
  `value=` was bound to the placeholder, which doesn't match any option. The browser
  rendered the first option visually but the form's state never updated unless the
  operator manually clicked. Save persisted the unchanged placeholder.
- **The placeholder is operator-visible.** It looks like a real format the system picked
  on the operator's behalf; in fact it's an arbitrary number that almost never matches
  reality. CLAUDE.md §"Hard-coding запрещён" explicitly disallows this pattern.

The fix needs two coordinated changes:

1. Stop carrying a placeholder format in the seed. Empty/unset is more honest than wrong.
2. Auto-populate the format (and the rest of the runnable shape) from the device catalog
   once detection has actually finished, so the operator sees real device-supported
   values from the first time they open the admin UI.

Alternatives considered:

1. **Keep the placeholder, validate at save time.** Conflicts with ADR-0010 ("trust the
   operator"). Even if accepted, the UI's stale-`value=` bug would still mislead the
   operator at the dropdown level.
2. **Keep the placeholder, refuse to mount the RTSP factory if format isn't a member of
   the device's catalog formats.** Same UI problem; same operator-confusion problem.
3. **Sentinel "empty" `VideoFormat` instance** (width=0, etc.). Magic value that every
   consumer needs to check for; same readability cost as null with worse type-safety.
4. **`Format` nullable + auto-seeder after detection.** Accepted.

## Decision

### Contract change

`VideoCaptureConfig.Format` and `AudioCaptureConfig.Format` become **nullable**:

```csharp
public sealed record VideoCaptureConfig
{
    public required string DeviceId { get; init; }
    public required VideoFormat? Format { get; init; }
}
```

`null` means "not yet configured" — the same semantic as the existing empty-string
convention on `DeviceId` and `encoder.video.element` / `encoder.audio.element`. The
runnability gate that lives upstream of the RTSP factory mount and producer pipeline open
adds `Format != null` to its existing "all required fields populated" checklist.

### Seed shape

`SourceConfigDefaults.FirstRun()` returns a not-runnable seed:

```
capture.video.deviceId   = ""
capture.video.format     = null
capture.audio.deviceId   = ""
capture.audio.format     = null
encoder.video.element    = ""
encoder.audio.element    = ""
encoder.preset           = Av1Opus   (architectural default per ADR-0004)
audio.layout             = OneByTwo  (most common stereo mic shape)
rtsp.port                = 8554
rtsp.mountPoint          = "/live"
listener.port            = 5444
```

No fake `30000/1001` placeholder. The seed deserialises cleanly, persists, but the
runnability gate refuses to mount the RTSP factory until the seeder or operator fills the
empty/null slots.

### Seeder flow

`SourceStartupHostedService` already triggers hardware detection on host start (auto-
bootstrap mode). The seeder logic extends that service: it subscribes to
`IHardwareDetectionService.CatalogUpdated`, and on each event:

1. Reads the current `SourceConfig` via `ISourceConfigStore.Current`.
2. If the config is already runnable (`IsRunnable(current)` — all required fields non-
   empty/non-null), returns without touching it. **Existing operator selections are
   never overwritten by detection re-runs** (manual `/api/capture/reprobe`,
   `/api/capture/hardware-detection/rebuild`).
3. Builds a "seeded" config from the catalog:
   - `capture.video.deviceId = catalog.Video.Devices[0].Id` (alphabetical-first).
   - `capture.video.format   = catalog.Video.Devices[0].Formats[0]` (largest by
     resolution; see [ADR-0017](0017-hardware-map-schema-versioning.md) §Format sort).
   - Audio symmetric.
   - `encoder.video.element` = first AVAILABLE SOFTWARE encoder from the current preset's
     codec list (`rav1enc` for `av1-opus`, `x264enc` for `h264-aac`). Hardware encoders
     are NEVER auto-selected — vendor-coupled, may not match operator hardware reliably;
     software encoders work everywhere and the operator can switch in Settings.
   - `encoder.audio.element` symmetric (`opusenc` / `avenc_aac`).
4. If the seeded config differs from `current`, writes it via
   `ISourceConfigStore.WriteAsync`.

If `catalog.Video.Devices` or `catalog.Audio.Devices` is empty (machine has no capture
hardware), the seeder leaves the corresponding slot empty/null. The config stays not-
runnable; operator plugs in hardware and triggers re-detection.

### Why the seeder owns the auto-fill (not `SourceConfigDefaults`)

`SourceConfigDefaults.FirstRun()` runs on host bootstrap, before hardware detection has
produced a catalog. Pre-detection it has no information to seed `deviceId` or
`encoder.element` against. Pushing that work to `OnCatalogUpdated` aligns the data
producer (`HardwareDetectionService`) and the data consumer (`SourceConfigStore` write)
on the same clock — detection finishes, catalog is in hand, seed runs.

The `ConfigChanged` event the seeder triggers via `WriteAsync` reaches RtspServerHost
(see [ADR-0019](0019-config-change-orchestrator-and-tcp-only.md)) which then mounts the
RTSP factory using the now-runnable config. No "boot-time race" — first-run host boots
with factory unmounted (`rtsp-server idle · factory NOT mounted`), then 5–15 s later
the seeder fills the config and the factory hot-mounts.

### Why software encoders specifically

Per CLAUDE.md §Кодеки + ADR-0004, `AV1+Opus` is the primary preset. The codec map lists
multiple encoders per codec (hardware: nvav1enc, qsvav1enc, mfh264enc, nvh264enc,
qsvh264enc; software: rav1enc, x264enc, opusenc, avenc_aac). Auto-picking a hardware
encoder is risky:

- Hardware encoders are vendor-coupled. nvav1enc on a non-NVIDIA host is "available:
  false" but its presence in the map can be misleading.
- Even when "available: true", hardware encoders can run into driver-version issues,
  context-conflict with other GPU users, etc. — runtime failures that aren't visible at
  probe time.
- Software encoders (rav1enc / opusenc / x264enc / avenc_aac) ship in the portable
  bundle and work on any CPU without extra configuration.

The seeder picks the **first software entry** in the codec list. The operator can
switch to hardware via the Settings tab if their machine warrants it.

## Consequences

- `VideoCaptureConfig.Format` / `AudioCaptureConfig.Format` are nullable in the
  contracts. Every consumer of these fields (RtspLaunchBuilder, CapturePipelineHost,
  CaptureSourceFactory, SourceConfigLogProjection) null-guards at the boundary and
  throws `InvalidOperationException` with a clear message if reached with null — the
  runnability gate makes this unreachable in practice, but the defensive throw makes
  the failure mode explicit if a future code path bypasses the gate.
- UI's controlled-`<select>` bug for the Video profile / Audio profile dropdowns is
  fixed in `SettingsForm.tsx` by a `useEffect` that auto-anchors the form's `format`
  field to the device's first published format whenever the current value doesn't
  match any option. This is a coordinated UI change that ships with the contract change.
- First-run host boot is now a two-phase observable: (1) seed written with empty slots
  (event 2002 in JSON log), (2) auto-seeded write with populated slots (event 4310).
  RtspServerHost logs `rtsp-server idle · factory NOT mounted ...` between the two.
- Manual operator workflow (no auto-seed, custom config edit) still works the same way —
  the seeder only fills empty slots, never overwrites a runnable config.
- ADR-0010's "no save-time validation" stance is preserved. The runnability gate is
  runtime preflight, not save-time validation.

## См. также

- `RizoCast.Contracts/Source/SourceConfig.cs` — `VideoCaptureConfig.Format` /
  `AudioCaptureConfig.Format` nullable declarations + XML-doc on the semantics.
- `RizoCast.Source/Config/SourceConfigDefaults.cs` — empty/null first-run seed.
- `RizoCast.Source/Hosting/SourceStartupHostedService.cs` — `OnCatalogUpdated`,
  `BuildSeededConfig`, `FirstAvailableSoftware` helpers.
- `clients/SourceAdminClient/src/pages/Settings/SettingsForm.tsx` — auto-anchor
  effects for format dropdowns.
- [contracts.md](../contracts.md) §`source.config.json` — operator-facing field reference
  for the nullable Format semantics.
