# gstreamer-sharp `Buffer(byte[])` constructor leaks one ref per buffer

> **Note for the operator filing this:** this draft is starter text only. The fork's
> `AGENTS.md` explicitly bans AI-written issue/MR descriptions and treats them as
> wasteful. Rewrite freely in your own voice, trim what you don't agree with, and
> own the final wording before submitting. Do not paste verbatim.

---

## Describe your issue

`new Gst.Buffer(byte[])` returns a `GstBuffer` with refcount 2 instead of 1. Every transfer-full consumer (`gst_app_src_push_buffer`, `gst_pad_push`, etc.) leaks one ref → the underlying `GstMemory` is never freed. The same pattern affects all transfer-full constructors that assign to `Raw` after `: base(IntPtr.Zero)` — `Buffer`, `Caps`, `Sample`, `Memory`, `Event`, `Message`, `Tag`, `Query`. `Buffer(byte[])` is the one we hit at production rates (audio pump pushing 50 chunks/sec).

## Expected Behavior

After `new Gst.Buffer(bytes)`, the wrapped `GstBuffer` has `refcount == 1` — caller owns one ref, hands it to a transfer-full consumer, downstream eventually unrefs to 0, native memory freed.

## Observed Behavior

`refcount == 2` after construction. Transfer-full consumer takes one. The orphaned ref keeps the buffer and its `GstMemory` alive forever. At ~3.8 KB per buffer × 50 pushes/sec = ~190 KB/sec native heap growth, monotonic, no recovery from GC or `Dispose`.

## Setup

- gstreamer-sharp built from `gitlab.freedesktop.org/gstreamer/gstreamer` `main` (`subprojects/gstreamer-sharp`).
- GStreamer 1.29.1, Windows 11 x64, MSVC build.
- .NET 10 / Roslyn, AOT off.
- Includes the previous `MiniObject.Ref/Unref/DisposeUnmanagedFunc` patch (the `Sample`/`Buffer`/`Memory` no-op-Dispose leak fix). Without that patch, this bug is invisible because everything leaks; with that patch, the `Dispose` path is sound and exposes this second leak in the construction path.

## Steps to reproduce the bug

Minimal repro:

```csharp
using Gst;
using Gst.App;

Application.Init();
var bin = (Pipeline)Parse.Launch("appsrc name=src is-live=true do-timestamp=false ! fakesink sync=false async=false");
var appsrc = (AppSrc)bin.GetByName("src");
appsrc.Caps = Caps.FromString("audio/x-raw,format=S16LE,rate=48000,channels=2,layout=interleaved");
bin.SetState(State.Playing);

var bytes = new byte[3840]; // 20 ms @ 48 kHz stereo S16
ulong pts = 0;
for (int i = 0; i < 100000; i++) {
    var buf = new Gst.Buffer(bytes);
    buf.Pts = pts;
    buf.Duration = 20_000_000UL;
    pts += 20_000_000UL;
    appsrc.PushBuffer(buf);
    buf.Dispose();
}
```

Run under `GST_TRACERS=leaks GST_DEBUG=GST_TRACER:7` and observe `GstBuffer` / `GstMemory` count in the trace report at process exit — one per `PushBuffer` invocation remains alive. Or measure the process working set: linear growth at `len(bytes) × push_rate`.

## How reproducible is the bug?

Always. Deterministic — every call to a transfer-full ctor on a `MiniObject` subclass over-refs by exactly one.

## Solutions you have tried

1. Disposed the `Gst.Buffer` after push: no effect (the previous `MiniObject` patch already makes Dispose unref correctly; the surplus ref was added during construction, not retained by the wrapper).
2. Set `appsrc.Owned = false` / various combinations: no effect (consumer ownership is the transfer-full call's responsibility, not the wrapper's).
3. Manual `gst_mini_object_unref(buffer.Handle)` after construction: works, eliminates the leak. Confirms the surplus-ref hypothesis. Not a sustainable fix.
4. Patched `Buffer(byte[])` ctor — the proposed fix below.

## Additional Information

Mechanism — trace `new Gst.Buffer(byte[])`:

1. `: base(IntPtr.Zero)` → `Opaque(IntPtr.Zero)` sets `owned = false`. The `Raw = IntPtr.Zero` assignment early-returns in the setter (value == _obj).
2. `Raw = gst_buffer_new_wrapped(ptr, len)` → returns refcount 1 per the function's `transfer: full` contract.
3. `Opaque.Raw` setter (`Source/glib/Opaque.cs`): assigns `_obj = value`, then unconditionally calls `Ref(_obj)`.
4. `MiniObject.Ref` (patched): guard `if (raw != IntPtr.Zero && !Owned)` passes (`Owned` is `false`), calls `gst_mini_object_ref(raw)` → **refcount becomes 2**.

The `Opaque.Raw` setter implicitly assumes the assigned pointer is `transfer: none` (peek / borrow), where re-ref is correct. Every transfer-full ctor that funnels through this setter inherits the wrong assumption. The same pattern affects:

- `Buffer` constructors via `gst_buffer_new`, `gst_buffer_new_allocate`, `gst_buffer_new_memdup`, `gst_buffer_new_wrapped`, `gst_buffer_new_wrapped_bytes`, `gst_buffer_new_wrapped_full`.
- `Caps` constructors (`gst_caps_new_*`, `gst_caps_from_string`).
- `Sample`, `Memory`, `Event`, `Message`, `Tag`, `Query` — all `MiniObject` subclasses constructed via the same pattern in generated code.

A complete fix would be in the binding generator (emit a different ctor template for transfer-full sources, or have the per-subclass Ref override differentiate). The patch below fixes only the custom `Buffer(byte[])` ctor — that's the construction site under sustained load in our use case. Generator-side fix is out of scope here.

## Fix

`subprojects/gstreamer-sharp/sources/custom/Buffer.cs`:

```diff
 public Buffer(byte[] data) : base(IntPtr.Zero) {
     IntPtr ptr = GLib.Marshaller.Malloc((ulong)data.Length);
     Marshal.Copy(data, 0, ptr, data.Length);
+    Owned = true;
     Raw = gst_buffer_new_wrapped(ptr, new UIntPtr((ulong)data.Length));
 }
```

`Owned = true` set before `Raw = ...` makes `MiniObject.Ref`'s `if (!Owned)` guard short-circuit inside the `Opaque.Raw` setter. The buffer keeps the refcount of 1 that `gst_buffer_new_wrapped` returned. Transfer-full consumer drains to 0 → memory freed.

Verified by running the repro above before and after the patch. Working-set trend on a 488-sample / 8-minute run goes from monotonic +200 KB/sec to flat (oscillates in a ~20 MB band with negative deltas as the allocator returns idle pages to the OS).

Generated transfer-full ctors keep the bug. They are not addressed by this patch.
