# 0016. `gst-rtsp-server` через minimal P/Invoke (managed bindings отсутствуют в GstSharpBundle)

- Date: 2026-05-14
- Status: Accepted
- Related: [ADR-0012](0012-gstreamer-sharp-acquisition-via-nuget.md) (GstSharpBundle pin), [ADR-0013](0013-portable-distribution-windows-x64.md) (bundle ships `gstrtspserver-1.0-0.dll`), Phase 1b plan §R1/R2/R3/R4.

## Context

Phase 1b W1b3 требует RTSP server для трансляции shared capture pipeline'а во внешние клиенты (VLC, Receiver). Plan §R1–§R4 предполагал managed C# bindings `gst-rtsp-server-sharp` (typed `Gst.RtspServer.RTSPServer`, `RTSPMediaFactory`, `RTSPClient` и связанные signals).

Reflection-проверка `GstSharpBundle.dll` 1.24.3-preview6 показала, что namespace `Gst.RtspServer` отсутствует. Bundle экспортирует только: `GLib`, `Gst` (core), `Gst.Audio`, `Gst.Rtsp` (protocol-level types: `RTSPMessage`, `RTSPConnection`, расширения для `rtspsrc` — ИСПОЛЬЗУЕТСЯ для receiver-side ingest, НЕ для server-side publishing), `Gst.Tags`, `Gst.Video`. Никаких server-side bindings нет.

Native runtime, наоборот, `gstrtspserver-1.0-0.dll` содержит — DLL whitelisted в `build/publish-source.ps1` line 84 (RuntimeBinFiles), верифицировано `Get-ChildItem D:\gstreamer\1.0\msvc_x86_64\bin` 2026-05-14.

Альтернативы:

1. **Перейти на upstream gstreamer-sharp official package** (где `gst-rtsp-server-sharp` присутствует как отдельная сборка). Нарушает ADR-0012 §Decision: «GstSharpBundle is the only viable 1.24-API NuGet path; native runtime stays operator-provisioned». Также: upstream binding'и для 1.24 LTS не публикуются на NuGet в актуальном состоянии — последний relevant релиз = 2024 mid-year, с известными issue по 1.24 ABI compat в `Gst.RtspServer.RTSPMedia` (см. gstreamer.freedesktop.org/issues/2871). Отвергнут.

2. **Использовать external managed RTSP server library** (Managed.Rtsp, rtsp-server-csharp). Нарушает контракт `rtsp-output.md` §Source RTSP Output: «RTSP server implementation: GStreamer `gst-rtsp-server` inside `RizoCast.GstBridge.Native`». Также: external library пришлось бы кормить RTP-пакетами через `appsink`, что несовместимо с ADR-0015 inter-element fan-out (consumer pipeline должен быть полным gst-pipeline). Отвергнут.

3. **Side-load `gst-rtsp-server-sharp.dll` из upstream binary release** + reference как `<Reference Include="...">`. Нет гарантии compat с GstSharpBundle's `Gst.Application` static init / `GLib.Object` marshalling — оба определены в обоих DLL'ах, могут конфликтовать на runtime. Также: один-офф binary не аудируем как NuGet supply chain. Отвергнут.

4. **Minimal P/Invoke surface** против native `gstrtspserver-1.0-0.dll`. Принят.

## Decision

Реализуется тонкий P/Invoke layer в `src/RizoCast.MediaCore.Source/Rtsp/Native/` поверх `gstrtspserver-1.0-0.dll` + `gobject-2.0-0.dll`. Layer покрывает **только** функциональность, требуемую Phase 1b acceptance: bind RTSP сервера на loopback, mount одной shared media factory с launch-string, hook `client-connected` + `closed` signals для интеграции с `ICaptureLifecycle`.

### Native API surface (~10 entry points)

| C function | Purpose |
| --- | --- |
| `gst_rtsp_server_new` | Создать сервер instance. |
| `gst_rtsp_server_set_service(server, port_str)` | Установить TCP port. |
| `gst_rtsp_server_set_address(server, "127.0.0.1")` | Bind loopback per OQ5. |
| `gst_rtsp_server_get_mount_points(server)` | Получить mount points object (transfer-full). |
| `gst_rtsp_server_attach(server, main_context)` | Aktiviere сервер на GLib main loop. |
| `gst_rtsp_media_factory_new` | Создать factory. |
| `gst_rtsp_media_factory_set_launch(factory, gst_parse_launch syntax)` | Указать pipeline для media. |
| `gst_rtsp_media_factory_set_shared(factory, gboolean)` | Shared media (один pipeline на всех клиентов одного mount). |
| `gst_rtsp_media_factory_set_enable_rtcp(factory, gboolean)` | RTCP включён. |
| `gst_rtsp_mount_points_add_factory(mounts, path, factory)` | Зарегистрировать на mount path (transfer-full factory). |

Плюс из `gobject-2.0-0.dll`:

| C function | Purpose |
| --- | --- |
| `g_signal_connect_data(instance, signal, callback, data, destroy_notify, flags)` | Подписаться на `client-connected` + `closed`. |
| `g_object_unref(obj)` | Освободить GObject ref. |
| `g_object_ref(obj)` | Поднять ref на native client pointer чтобы пережить marshalled callback. |

### Lifetime management

GObject reference counting обёрнут в managed `SafeHandle` subclasses (`RtspServerSafeHandle`, `RtspMediaFactorySafeHandle`, `RtspMountPointsSafeHandle`). `ReleaseHandle()` → `g_object_unref`. Server-side mount-points + factory ownership передаётся серверу (`transfer-full` через `add_factory` / `attach`); managed wrapper держит изолированный ref до Dispose.

### Signal callbacks

C callback signature для `client-connected`: `void (*)(GstRTSPServer *server, GstRTSPClient *client, gpointer user_data)`. Managed:

```csharp
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
private delegate void ClientConnectedNativeCallback(IntPtr server, IntPtr client, IntPtr userData);
```

`GCHandle` на managed user-data object pinned для всей жизни сервера; `destroy_notify` callback освобождает handle при `g_object_unref(server)`. Client'ский `closed` signal hook на каждый `GstRTSPClient*` regисtрируется внутри `client-connected` handler'а, со своим pinned GCHandle, освобождаемым в `closed` callback.

### Lauch-string approach

`set_launch` принимает `gst_parse_launch` syntax. Reference catalog_03.c (см. lines 349–411 для video encoder/pay, 226–283 для audio encoder/pay) использует ровно этот path. Managed bin-construction через `DoCreateElement`/`Construct` override отвергнут: (a) требует override GObject vtable из managed code (не доступно без custom GObject type registration), (b) launch-string матчит reference точно, (c) `RTSPMediaFactory.Shared = true` уже даёт нам один pipeline на всех клиентов одного mount — то же самое, что хочется от ADR-0015's RTSP consumer pipeline.

В нашей integration RTSP consumer pipeline = pipeline, который gst-rtsp-server создаёт из launch-string при первом client connect. Launch string начинается с `( intervideosrc channel="..." ! ... ! rtp*pay name=pay0 pt=96  interaudiosrc channel="..." ! ... ! rtp*pay name=pay1 pt=97 )` — то есть полный consumer pipeline в смысле ADR-0015, поднимающий media из producer'ов inter-channel'ов.

### Что P/Invoke layer НЕ делает

- Полный wrap всех gst-rtsp-server API (auth, TLS, multicast, etc.) — out of scope для Phase 1b. Будет расширяться по мере необходимости.
- Конверсия signals в managed events с типизированным EventArgs — упрощено до `Action<IntPtr clientHandle>` для `ClientConnected`, `Action` для `Closed`. Caller обязан корректно ref'ить `clientHandle` если он переживёт callback (через `g_object_ref` хелпер).
- Override managed pipeline construction — `set_launch` достаточно (см. выше).

### Bundle whitelist impact

`gstrtspserver-1.0-0.dll` уже в `$RuntimeBinFiles`. Никаких новых entries не нужно. Native exports проверяются через runtime `LoadLibrary` + `GetProcAddress` (P/Invoke automatic resolution через DllImport) — отсутствие DLL surface'ится как `DllNotFoundException` на первом `gst_rtsp_server_new` call, что обработается в `RtspServerHost.ExecuteAsync` как fail-fast.

## Consequences

- Новый module `RizoCast.MediaCore.Source.Rtsp.Native` (internal types). Single-file P/Invoke surface (~150 LOC) + 3 SafeHandle subclasses + RtspServerHost wrapper.
- Если future GstSharpBundle release добавит `Gst.RtspServer`, миграция возможна без изменения публичных API (RtspServerHost остаётся, internal wrappers заменяются). До тех пор — P/Invoke единственный путь.
- Phase 2 (Receiver-side) использует `Gst.Rtsp` (rtspsrc client) — managed, доступен в GstSharpBundle. Этот ADR не затрагивает receiver-side.
- Test coverage: Phase 1b — manual VLC только, как и весь проект. Когда automated tests появятся, нужен P/Invoke mock layer.

## Open considerations

- **Multi-callback marshalling.** Каждый `g_signal_connect_data` создаёт pinned `GCHandle`. Утечки обнаруживаются только через `destroy_notify`, который вызывается только при `g_object_unref` на signal owner. Сценарий: client connect → signal hook → client closed signal fires → managed callback освобождает свой GCHandle. Server-level GCHandle (для `client-connected`) живёт пока живёт server — освобождается в RtspServerHost.Dispose.
- **GLib MainLoop conflict.** `gst_rtsp_server_attach(IntPtr.Zero)` использует default `GMainContext`. Этот context должен быть running через `g_main_loop_run` на отдельном thread'е (managed `Thread` создаётся в `RtspServerHost.ExecuteAsync`). Если ASP.NET Core hosting когда-нибудь начнёт использовать default GMainContext — конфликт; митигировано тем, что мы используем `GLib.MainLoop` обёртку из GstSharpBundle, не raw GLib API.
- **Native exception propagation.** P/Invoke ошибки (DllNotFoundException, EntryPointNotFoundException) пробрасываются как .NET исключения через handler в `RtspServerHost` → `IHostedService` fails to start → host shutdown с понятной ошибкой. GLib runtime errors (например, port in use) surface через `gst_rtsp_server_attach` возврат 0 → mapped to `RtspServerStartFailed` error code.

## См. также

- [ADR-0012](0012-gstreamer-sharp-acquisition-via-nuget.md) — pin GstSharpBundle.
- [ADR-0013](0013-portable-distribution-windows-x64.md) — bundle ships `gstrtspserver-1.0-0.dll`.
- [ADR-0015](0015-branch-gating-via-inter-elements.md) — RTSP consumer pipeline через `intervideosrc`/`interaudiosrc`.
- `docs/phases/phase-1b-plan.md` §R1–§R4 — execution plan (refers to managed bindings, теперь читается через линзу этого ADR).
- Reference: gst-rtsp-server API docs (gstreamer.freedesktop.org/documentation/gst-rtsp-server/index.html).
