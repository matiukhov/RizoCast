# 0022. gstreamer-sharp acquisition: in-repo fork built from upstream + ref-leak patch

- Date: 2026-05-16
- Status: Accepted

## Context

[ADR-0012](0012-gstreamer-sharp-acquisition-via-nuget.md) pinned `GstSharpBundle 1.24.3-preview6` as the managed-binding source. That decision held until the Phase 1b preview wave (W1b2/P4) ran for a sustained period: a 60 s preview session leaked process commit memory at ~7.5 MB/s and the host eventually OOM'd in `g_malloc` (one observed crash: `GLib-ERROR: failed to allocate 777746 bytes`, exactly one 960×540 NV12 frame).

A 2026-05-16 bisection isolated the leak path conclusively:

1. **Variant (a) — remove the `using` on `sample.Buffer`.** No change in leak rate.
2. **Variant (b) — replace `Buffer.ExtractDup` with `Buffer.Map` + `Marshal.Copy` + `Buffer.Unmap`.** No change.
3. **Swap the entire managed binding to a fork built from upstream `gitlab.freedesktop.org/gstreamer/gstreamer` (`subprojects/gstreamer-sharp`, against system GStreamer 1.29.1).** Same leak, same rate.
4. **Replace `AppSink` with `fakesink` (same producer + consumer graph, no managed callback).** Leak disappears entirely.
5. **`GST_TRACERS=leaks` against the AppSink configuration.** After 60 s: `GstSample × 465 / GstBuffer × 464 / GstMemory × 464 / GstMessage × 931` still alive at `gst_deinit` — exact 1:1:1 ratio with `appsink.PullSample()` invocations plus bus traffic.

Root cause traced to the binding generator: `GLib.Opaque` defines `protected virtual void Ref/Unref(IntPtr) { }` as empty no-op placeholders that every subclass must override with a type-specific P/Invoke. The generator emits these overrides correctly for non-MiniObject opaque types (`AtomicQueue`, `Promise`, `DateTime`, `RTSPWatch`) but **misses every `GstMiniObject` subclass** — `Sample`, `Buffer`, `Memory`, `Message`, `Caps`, `Event`, `Tag`, … inherit the empty bases. `Opaque.Dispose()` runs `Raw = IntPtr.Zero`, the setter dispatches `Unref(_obj)`, the call lands on `Opaque`'s empty default, `gst_mini_object_unref` is never invoked. The C# wrapper is reclaimed, the native object leaks forever. The bug exists in both `GstSharpBundle 1.24.3-preview6` and upstream `gstreamer-sharp` HEAD because both descend from the same generator.

Three alternatives considered for the fix:

1. **Native P/Invoke in RizoCast.** Wrap every leaky type behind our own thin interop in `RizoCast.MediaCore.Source/Native/`. Localised — preview branch first, then recording / levels / etc. Rejected: scales linearly with every new AppSink consumer and every new MiniObject use site. Buffer / Memory / Sample / Message all leak; future recording branch + LL-DASH consumer will need the same workaround.
2. **Stay on `GstSharpBundle`, patch via runtime monkey-patching.** Not realistic in .NET — the override chain is virtual-method dispatch frozen at compile time.
3. **In-repo fork of upstream `gstreamer-sharp`, patch the binding at the `MiniObject` layer, build out-of-tree via meson, commit the produced DLLs.** One-line architectural fix that lifts every MiniObject subclass at once.

Option 3 wins. The patch is minimal and localised; the LGPL-2.1 binary objection from ADR-0012's context still applies, addressed in §Consequences below.

## Decision

- **Fork upstream `gstreamer-sharp`** from `gitlab.freedesktop.org/gstreamer/gstreamer` (`subprojects/gstreamer-sharp`). Built against system GStreamer 1.29.1 MSVC x86_64 via meson/ninja, producing three managed DLLs: `gstreamer-sharp.dll`, `glib-sharp.dll`, `gio-sharp.dll`.
- **Apply the MiniObject ref-leak patch** to `subprojects/gstreamer-sharp/sources/custom/MiniObject.cs`. The patch adds two P/Invokes (`gst_mini_object_ref`, `gst_mini_object_unref`) and overrides `Ref`/`Unref`/`DisposeUnmanagedFunc` on `Gst.MiniObject`. Every subclass without its own override (Sample, Buffer, Memory, Message, Caps, Event, Tag, …) inherits the correct behaviour. `gst_buffer_unref` / `gst_sample_unref` / etc. are thin macros over `gst_mini_object_unref` in `gst/gstminiobject.h`, so the generic call is semantically identical to the type-specific one — subclasses that already have their own override (e.g. `Gst.Query`) keep them and win via override resolution.
- **Commit the produced DLLs to `<repo>/libs/`** alongside their `.dll.config` siblings (Mono dllmap; harmless no-op on Windows .NET, kept for cross-platform symmetry).
- **Reference via `<Reference HintPath="..\..\libs\..."/>`** in `RizoCast.MediaCore.Source.csproj` and `RizoCast.Source.csproj`. `Directory.Packages.props` no longer carries a `GstSharpBundle` PackageVersion.
- **Upstream the patch** as a GitLab issue + MR against `gstreamer/subprojects/gstreamer-sharp` so the project no longer needs to ship a local-built fork once accepted. Fork-shipping is the durable fallback if upstream rejects or stalls.
- **Native runtime path stays operator-provisioned** (or bundled via `build/publish-source.ps1`, ADR-0013), same as ADR-0012's §Decision. Only the managed-binding acquisition changed.

The patch (`subprojects/gstreamer-sharp/sources/custom/MiniObject.cs`):

```csharp
[DllImport("gstreamer-1.0-0.dll", CallingConvention = CallingConvention.Cdecl)]
static extern IntPtr gst_mini_object_ref(IntPtr raw);

[DllImport("gstreamer-1.0-0.dll", CallingConvention = CallingConvention.Cdecl)]
static extern void gst_mini_object_unref(IntPtr raw);

protected override void Ref(IntPtr raw)
{
    if (raw != IntPtr.Zero && !Owned)
    {
        gst_mini_object_ref(raw);
        Owned = true;
    }
}

protected override void Unref(IntPtr raw)
{
    if (raw != IntPtr.Zero && Owned)
    {
        gst_mini_object_unref(raw);
        Owned = false;
    }
}

protected override Action<IntPtr> DisposeUnmanagedFunc
{
    get { return gst_mini_object_unref; }
}
```

Verification — same reproducer (60 s preview, AppSink at 10 fps, `GST_TRACERS=leaks`) after the patch:

| Object type    | Before patch | After patch |
| -------------- | ----------: | ----------: |
| GstSample      |         465 |           1 |
| GstBuffer      |         464 |           3 |
| GstMemory      |         464 |           3 |
| GstMessage     |         931 |           0 |
| Process commit |   +1.1 GB / 60 s |  80–150 MB oscillation |

Residual `1 Sample / 3 Buffer / 3 Memory` are in-flight at `gst_deinit` (pipeline shutdown overlapped with a final AppSink callback), not a monotonic leak.

A second, unrelated 30 s shutdown delay surfaced during the same diagnostic round: the MJPEG preview endpoint's `cts` was linked only to `HttpContext.RequestAborted`, so Ctrl+C waited `HostOptions.ShutdownTimeout` (30 s default) before Kestrel force-aborted the long-poll. Fixed in `RizoCast.Source/Api/PreviewEndpoints.cs` by linking the cts to `IHostApplicationLifetime.ApplicationStopping` as well. This is not a binding-related decision; it lives here only because the symptom co-discovered with the leak fix.

### 2026-05-22 follow-up — `Buffer(byte[])` refcount-inflation patch

A second leak surfaced through the test-mode multichannel audio path: ~192 KB/sec sustained native growth at 50 chunks/sec × ~3840-byte audio buffers pushed through `appsrc.PushBuffer(new Gst.Buffer(byte[]))`. Localised via temporary per-pad buffer-count probes + memory-rate sampling that showed `ws-delta` correlating exactly with `bufferBytes × pushRate` over a 7-minute steady-state run (131 → 213 MB linear growth).

Root cause: every transfer-full constructor that follows the pattern `: base(IntPtr.Zero)` followed by `Raw = gst_*_new_*()` over-refs the freshly-allocated MiniObject. The chain:

1. `: base(IntPtr.Zero)` → `Opaque(IntPtr.Zero)` → `owned = false`, `Raw` setter early-returns (value == _obj == Zero).
2. `Raw = gst_buffer_new_wrapped(...)` → returns `refcount = 1` per the function's `transfer: full` contract.
3. `Opaque.Raw` setter (gtk-sharp): assigns `_obj`, then unconditionally calls `Ref(_obj)`.
4. `MiniObject.Ref` (the 2026-05-16 patch): guard `if (!Owned)` passes — `Owned` is `false` from the `base(IntPtr.Zero)` ctor — so `gst_mini_object_ref(raw)` runs. **Refcount becomes 2.**
5. Pipeline-side `gst_app_src_push_buffer` is `transfer: full`, consumes one ref → refcount stays at 1 → buffer never freed.

The `Opaque.Raw` setter convention assumes the assigned pointer came from a `transfer: none` source (peek / borrow), where re-ref is correct. Transfer-full constructors that funnel through the setter inherit the wrong assumption. The same anti-pattern affects every other transfer-full ctor that uses `Raw = gst_*_new_*()`: other `Buffer` overloads (`gst_buffer_new`, `gst_buffer_new_allocate`, `gst_buffer_new_memdup`, `gst_buffer_new_wrapped_bytes`, `gst_buffer_new_wrapped_full`), `Caps` (`gst_caps_new_*`), `Sample`, `Memory`, `Event`, `Message`, `Tag`, `Query`. Impact in RizoCast is dominated by per-frame audio buffers; the per-pipeline-setup leaks (one `Caps` per `BuildVideoCaps`/`BuildAudioCaps`, etc.) are sub-KB per acquire/release cycle and not operationally visible.

**Patch** in `subprojects/gstreamer-sharp/sources/custom/Buffer.cs` — pre-set `Owned = true` before assigning `Raw` so the setter's auto-`Ref` short-circuits on the `MiniObject.Ref` guard:

```csharp
public Buffer(byte[] data) : base(IntPtr.Zero) {
    IntPtr ptr = GLib.Marshaller.Malloc((ulong)data.Length);
    Marshal.Copy(data, 0, ptr, data.Length);
    Owned = true;                                                           // <-- added
    Raw = gst_buffer_new_wrapped(ptr, new UIntPtr((ulong)data.Length));
}
```

Verification — same `BuildMultichannelTestAudio` pump configuration:

| Iteration                                       | WS delta over run | Rate          |
| ----------------------------------------------- | ----------------: | ------------: |
| Original (need-data signal, no rate limit)      |  +1500 MB / 9 s   | +170 MB/sec   |
| Wall-clock pump (50 Hz), no fork patch          |   +82 MB / 7 min  |  +200 KB/sec  |
| Pump + RizoCast-side `gst_mini_object_unref`    |    +6 MB / 7.5 min |  +14 KB/sec  |
| **Pump + this fork patch**                      |  **−15 MB / 8 min** | **−31 KB/sec** |

Final rate is negative because allocator/GC return idle pages to the OS during the run — the pipeline holds at 194–213 MB working set with no monotonic trend. Latent generated-ctor leaks (Caps, etc.) remain in scope of a future fix but are not operationally relevant — they leak fixed bytes per pipeline open, not per buffer pushed.

The two RizoCast-side workarounds added during diagnosis (`OnPipelineClosing` cleanup callback in `CaptureSource` + wall-clock pump task in `CaptureSourceFactory.BuildMultichannelTestAudio`) are retained: the pump task is still necessary because need-data semantics with sync=false downstream sinks over-fires regardless of the binding bug. The pump is the right test-mode design even with a bug-free binding.

**Overlay re-introduction as a control.** The 2026-05-21 hypothesis that `basetextoverlay` (clockoverlay / textoverlay / timeoverlay base class) leaks one input-buffer ref per frame produced the decision to remove the overlay entirely. The audio-leak fixes above demonstrate that the previously-measured ~70 MB/sec growth was at least partially masked by the audio pump leak. With both audio-side leaks gone, the test-mode video source has been switched to `videotestsrc → timeoverlay` (default `time-mode=buffer-time`, `HH:MM:SS.fff` running-time burned in at top-left). `timeoverlay` produces a fresh string every video frame but the FORMAT is fixed, so Pango's layout cache hits the same ~30 unique strings/sec rather than the unbounded explosion of the 2026-05-21 managed-Timer + textoverlay.Text iteration (39 GB / 20 min). The next steady-state run after deploy will confirm whether `basetextoverlay` actually leaks — if working-set grows at ~93 MB/sec (1080p30 I420 frame rate), the original diagnosis stands and we fall back to a managed-compositor implementation; if working-set stays flat (matching the 8-minute clean run on the overlay-less build), the original attribution was a misread.

## Consequences

- **LGPL-2.1 binaries enter the repo** (`<repo>/libs/gstreamer-sharp.dll`, `glib-sharp.dll`, `gio-sharp.dll` ~ 4 MB combined). ADR-0012's operator veto on committing the LGPL binary is explicitly revisited here because the alternative — per-developer meson build of gstreamer-sharp against the right native version — adds Meson/Ninja/MSVC to every clean clone, contradicting the "single SDK target = .NET 10" goal. Compliance: `build/publish-source.ps1` emits `LICENSES/README.txt` with attribution + LGPL-2.1 full text (existing infrastructure from ADR-0013, now points at the fork instead of the NuGet package).
- **Fork-rebuild workflow.** The bindings rebuild manually when upstream `gstreamer-sharp` API surface changes or when our patch needs an update. Commands documented in this ADR's §Build appendix below; expected frequency is near-zero (binding API has been stable across 1.18 → 1.29).
- **GStreamer native version pin moves to 1.29.x.** Fork is built against 1.29.1 binding ABI. ADR-0014's "GStreamer 1.24.x LTS" pin was removed from `build/publish-source.ps1` (commit 2026-05-16) — bundle now accepts any 1.24+ MSVC build that ships the curated plugin set, and the smoke-test `gst-inspect` self-check is the gate. ADR-0014 marked partially superseded by this ADR (rav1e SW AV1 substitution remains in force; only the 1.24-LTS pin part is dropped). `gstcoretracers.dll` added to the bundle whitelist to keep `GST_TRACERS=leaks` available as a diagnostic on operator machines.
- **`Gst.Application.Deinit` is not exposed by the fork** — wired via direct P/Invoke `gst_deinit` in `RizoCast.Source/Capture/GstRuntime.Deinit()`, called from `Program.cs` `finally` after `app.Run()`. Lets `GST_TRACERS` final reports fire at process exit. Idempotent, safe to leave in permanently.
- **ADR-0001 still in force.** No bridge layer; we replaced the binding acquisition mechanism, not the architecture.
- **ADR-0016 unaffected.** Native P/Invoke for `gst-rtsp-server` continues — the fork doesn't expose `Gst.RtspServer` managed types any more than `GstSharpBundle` did.
- **Risk: out-of-sync fork.** If upstream accepts the patch but adds breaking changes elsewhere, our pinned DLL diverges from a fresh upstream rebuild. Mitigation: the upstream issue/MR is the long-term sync point; if accepted, the next fork rebuild captures upstream + our patch as a single tested unit. If the MR stalls, we hold on the pinned DLL — there is no expiry pressure on a known-good binding.

### Build appendix — rebuilding the fork

1. Clone `gitlab.freedesktop.org/gstreamer/gstreamer`, set up meson: `meson setup builddir`.
2. Apply the MiniObject patch (above) to `subprojects/gstreamer-sharp/sources/custom/MiniObject.cs`.
3. Build: `ninja -C builddir subprojects/gstreamer-sharp/sources/gstreamer-sharp.dll`. On Windows, csc resolution needs Visual Studio Build Tools 2022 Roslyn `csc.exe` on PATH (Mono's `csc.bat` works for the wrapper but crashes on `marshal-ilgen.c:6239` for this codebase; `.NET SDK`'s `Roslyn/bincore/csc.dll` requires explicit mscorlib references the meson rsp doesn't carry).
4. Copy outputs into `<repo>/libs/`:
   ```
   cp builddir/subprojects/gstreamer-sharp/sources/gstreamer-sharp.dll     <repo>/libs/
   cp builddir/subprojects/gtk-sharp/Source/glib/glib-sharp.dll            <repo>/libs/
   cp builddir/subprojects/gtk-sharp/Source/gio/gio-sharp.dll              <repo>/libs/
   ```
   (`.dll.config` files come from the same source directories and stay alongside their DLLs.)
5. `dotnet publish src/Source.Host/Source.Host.csproj` picks them up via the existing `<Reference HintPath>` declarations.

See: [ADR-0001](0001-gstreamer-sharp-no-native-bridge.md), [ADR-0012](0012-gstreamer-sharp-acquisition-via-nuget.md) (superseded), [ADR-0013](0013-portable-distribution-windows-x64.md), [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md) (LTS-pin part superseded), upstream GitLab issue (`<URL TBD when filed>`).
