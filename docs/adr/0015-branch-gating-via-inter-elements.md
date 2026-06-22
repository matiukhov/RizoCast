# 0015. Branch gating через inter-element fan-out (один producer pipeline + N consumer pipelines)

- Date: 2026-05-14
- Status: Accepted
- Supersedes: ADR-0011 §OQ1 (выбор valve vs pad probes для branch gating) — оба варианта отвергнуты в пользу третьего подхода.
- Reference implementation: `D:/Projects/srs/RizoCast/src/RizoCast.GstBridge.Native/src/rizocast_gstbridge_catalog_03.c`, `D:/Projects/srs/RizoCast/docs/implementation/rtsp-output.md`.

## Context

Phase 1b W1b2 реализовал ADR-0011 «один shared pipeline через `tee` fanout» с **`valve` элементами** в начале каждой consumer branch (preview, rtsp). При `consumerKind.refcount` 0 → 1 host'ил valve `drop=false`, обратно при 1 → 0 — `drop=true`. ADR-0011 §OQ1 явно выбрал valve как default, альтернативой числились pad probes.

На реальном железе обнаружились **два class of bugs**:

1. **`valve drop=true` роняет stream events** (caps, segment, stream-start), не только буферы. В GStreamer 1.24.x valve element propagates `drop` через `gst_pad_event_default` short-circuit для serialized events. Downstream элементы branch'и (`videoconvert`/`jpegenc`/`appsink` для preview; `audiomixmatrix`/`encoder` для RTSP) никогда не получают caps → застревают в PAUSED → pipeline-level `GetState(timeout=5s)` фиксирует `reached=Paused pending=Playing`. Первое же `Acquire` падает по таймауту.

2. **`audiointerleave` deadlock** (GstAggregator-derived). Сначала маскировался valve-проблемой, но и после workaround оставался: aggregator не идёт в PAUSED без хотя бы одного sink pad'а, а sink pads создавались только в `deinterleave.NoMorePadsEvent` handler — который не срабатывал, пока upstream valve дропал caps event. Chicken-and-egg между двумя дефектами. (Audio matrix issue решён отдельным PR1 — переход на `audiomixmatrix`, см. [ADR-0009 §Implementation](0009-audio-layout-enum-with-cyclic-fill.md#implementation-phase-1b-pr1-2026-05-14).)

Валидация альтернатив для W1b3:

- **Pad probes** (ADR-0011 §OQ1 backup). Корректно решает event-propagation проблему (probe фильтрует buffers, не events). Однако ВСЕ элементы branch'и остаются в pipeline и работают вхолостую — для W1b3 RTSP branch с `rav1enc`/`nvh264enc` encoder'ом это горящий CPU/GPU при нулевой нагрузке (preview-only сессия). Отвергнут.
- **Bin add/remove dynamically**. Прицеплять/отцеплять консьюмер-bin к live producer pipeline через `pad_block` probe + `bin.add/remove + sync_state_with_parent`. Сложно, race-prone, encoder negotiation latency бьёт по wall-clock при каждом attach. Отвергнут.
- **Valve at consumer/encoder boundary**. Поставить valve максимально downstream (прямо перед `appsink`/encoder), все upstream элементы всегда работают. Решает event problem (caps уже договорились до valve), но CPU расход encoder'а ненулевой даже когда branch «закрыт». Отвергнут.
- **Inter-element fan-out** (выбор reference project). Один producer pipeline эмитит через `intervideosink`/`interaudiosink` в process-global registry; N consumer pipelines подключаются к этим channel'ам через `intervideosrc`/`interaudiosrc`, каждый — собственный pipeline с собственным state-machine, bus, lifecycle. Принят.

## Decision

**Capture pipeline разделяется на producer + N consumer pipelines, связанных через GStreamer inter-element pair** (`gstinter.dll` из gst-plugins-bad).

### Producer pipeline (всегда работает пока есть хотя бы один consumer)

```
video chain:
  <videoSrc> → videoconvert → capsfilter → tee
                                           ├→ queue → intervideosink channel="cam_<hostId>_video"
                                           └→ (first-buffer probe — used at OpenAsync time, see below)

audio chain:
  <audioSrc> → audioconvert → capsfilter → tee
                                           ├→ queue → level → fakesink           [always-on level tap]
                                           └→ queue → interaudiosink channel="cam_<hostId>_audio"
                                                      max-lateness=100ms
```

`level` element остаётся на producer side — `/api/capture/levels` работает независимо от наличия preview/rtsp consumer'ов. `AudioLayoutMatrix` (per ADR-0009) **больше НЕ инстанциируется на producer** — она переезжает на per-consumer основу (RTSP consumer pipeline в W1b3/Q1).

### Consumer pipelines (по одному на каждый активный consumer kind)

```
preview consumer (`OpenBranch("preview")` builds it):
  intervideosrc channel="cam_<hostId>_video" timeout=2s do-timestamp=true
    → videoconvert → videoscale → videorate(drop-only) → capsfilter(I420,Wp,10/1)
    → jpegenc(q=60) → appsink(emit-signals,max=1,drop,sync=false)

rtsp consumer (W1b3/R3 builds it via RTSPMediaFactory.Construct callback):
  intervideosrc channel="cam_<hostId>_video" timeout=2s
    → videoconvert → <encoder> → <rtp pay>
  interaudiosrc channel="cam_<hostId>_audio" buffer-time=20ms latency-time=10ms period-time=10ms
    → audiomixmatrix (per ADR-0009) → audioconvert → capsfilter → <encoder> → <rtp pay>
```

«manual» consumer kind (per ADR-0011 §"force-open") — **producer-only, без consumer pipeline**. Operator вызывает `POST /api/runtime/start` (W1b4/T2) → lifecycle прибавляет `manual:1` → producer открывается + `level` tap работает → operator видит levels, но не preview/rtsp (если они независимо не acquired).

### Channel namespacing

Каждый `CapturePipelineHost` instance генерирует host-scoped GUID prefix (`cam_<hostId>_video|audio`). gst-plugins-bad inter-element registry — process-global; namespacing защищает от cross-talk при гипотетических multiple host instances (test fixtures, misconfigured DI scope). Reference project использует фиксированные channel names потому что ровно один host работает в process — мы тоже, но defensive.

### Producer-consumer startup race

`intervideosrc._create()` blocks внутри native code до тех пор пока соответствующий `intervideosink` не зарегистрирует channel + не push'нёт хотя бы один buffer. Если consumer pipeline идёт в PLAYING до того как producer reach'ит PLAYING + emit first buffer — consumer виснет на caps negotiation. Mitigation:

1. `CapturePipelineHost.OpenAsync` после успешного `GetState(Playing)` на producer'е добавляет one-shot pad probe (`PadProbeType.Buffer`) на `intervideosink.sink` через `Gst.Pad.AddProbe`. Probe сигналит `TaskCompletionSource<bool>` и удаляет себя возвратом `PadProbeReturn.Remove`.
2. `OpenAsync` ждёт TCS с 2-секундным timeout (значение из reference `rizocast_gstbridge_catalog_03.c:585`). Если timeout — producer reached Playing но не эмитит → bus error извлекается и пробрасывается как `InvalidOperationException`.
3. После TCS signal — producer гарантированно публикует frames, любые consumer pipelines могут безопасно стартовать. Consumer's `intervideosrc timeout=2s` — defence-in-depth.

### Async OpenBranch / CloseBranch

`ICapturePipelineHost.OpenBranch` / `CloseBranch` теперь `async Task` (раньше void). Причина: encoder branch'и в W1b3 могут block'ировать state-change до 2-3 секунд (intervideosrc startup wait + encoder negotiation). Lifecycle (`CaptureLifecycle.AcquireAsync`/`ReleaseAsync`) уже async — await поверх async OpenBranch естественно. **Per-kind `SemaphoreSlim`** в `CapturePipelineHost` сериализует Open/Close для одного kind'а, защищая от race при rapid acquire/release.

### Per-consumer bus error handling

Каждый consumer pipeline получает свой `BranchPipelineHost` wrapper с собственным background bus poll worker. Error message → `Faulted` event → `CapturePipelineHost.OnBranchFaulted` disposes только этот consumer. **Producer pipeline никогда не tear'ится из-за consumer fault'а** — оператор видит «preview broken» без потери RTSP stream'а и vice versa.

## Consequences

- ADR-0011 §«Pipeline topology» переписывается: «один shared pipeline через tee fanout» → «один producer pipeline + N consumer pipelines via inter-element fan-out». ADR-0011 §OQ1 marked **Resolved 2026-05-14**: оба варианта (valve, pad probes) отвергнуты, inter-element pivot принят.
- `RizoCast.MediaCore.Source.Lifecycle.ICapturePipelineHost`: `OpenBranch` / `CloseBranch` сигнатуры → `async Task`.
- `RizoCast.MediaCore.Source.Pipeline.CapturePipelineHost`: full rewrite. Single producer pipeline + `Dictionary<kind, BranchPipelineHost>` + per-kind SemaphoreSlim. Channel namespacing через host-instance Guid.
- `RizoCast.MediaCore.Source.Pipeline.PreviewBranchBuilder`: возвращает `GstPipeline` (полный consumer pipeline) вместо handles в shared pipeline.
- Новый `RizoCast.MediaCore.Source.Pipeline.BranchPipelineHost`: owns single consumer Pipeline + bus watcher + `Faulted` event.
- `AudioLayoutMatrix` остаётся в репо (PR1 swap к `audiomixmatrix`), но в PR2 producer не инстанциирует matrix. W1b3/Q1 переезжает matrix в RTSP consumer pipeline.
- Bundle whitelist: `gstinter.dll` добавлен в `$PluginFiles`. `intervideosink`, `intervideosrc`, `interaudiosink`, `interaudiosrc` добавлены в `$MustPlugins`.
- **Reference project использует native P/Invoke bridge.** Мы реализуем тот же architectural pattern через managed gstreamer-sharp — каждый pipeline это `Gst.Pipeline` instance, bus watcher на managed `Task.Run`, pad probe через `Gst.Pad.AddProbe(PadProbeType.Buffer, callback)`.

### Что НЕ изменилось

- ADR-0011 §«15-second grace timer» — refcount + `Task.Delay(15s)` + cancel-on-acquire всё ещё в `CaptureLifecycle.cs`. Grace применяется к **producer pipeline** только (не к consumer pipelines). Consumer pipelines tear'ятся immediately на 1→0 per-kind refcount.
- ADR-0011 §«Audio levels — pre-matrix» — level tap всё ещё на producer side, всё ещё перед matrix. Matrix теперь в consumer pipeline, но это не нарушает invariant: level измеряет физические channels из capture device.
- ADR-0011 §«AudioLayout immutable в пределах runtime session» — matrix per consumer pipeline означает что layout fix'ится при OpenBranch(rtsp) (W1b3) и не меняется до соответствующего CloseBranch. ADR-0009 cyclic-fill rule unchanged.

### Trade-offs

- **Inter-element ringbuffer latency.** `intervideosrc`/`interaudiosrc` имеют small ringbuffer (~200ms default). Reference project hardcodes `interaudiosink latency-time=10ms period-time=10ms buffer-time=20ms` чтобы минимизировать; мы делаем так же. Для preview (10Hz JPEG) и RTSP (LL-DASH target 2-4s end-to-end) — ниже порога заметности.
- **Numeric цена.** Каждый buffer проходит через native ringbuffer (memcpy с lock). Для NV12 1080p30 — ~93 MB/s через ringbuffer = тривиально на современном железе. Для audio 48kHz S16 stereo — ~190 kB/s = noise.
- **Сложность lifecycle.** Producer + N consumers vs single pipeline = больше state to track. Mitigation: `BranchPipelineHost` инкапсулирует per-consumer lifecycle; `CapturePipelineHost` владеет dictionary + per-kind locks.
- **Bus watcher per consumer.** Каждый consumer pipeline получает background worker (один `Task.Run` per branch). Для типичной операторской сессии (1 preview + 1 rtsp + 1 manual = 2 consumer pipelines max) — 2 threads на bus polling. Tolerable.

## Open considerations

- **Clock synchronization for RTSP A/V sync** (W1b3). `intervideosrc` stamps timestamps from its own clock; producer's clock не shared автоматически по консьюмер pipelines. Для preview JPEG это OK, для RTSP audio/video sync — нужно либо явный `pipeline.UseClock(sharedSystemClock)` на consumer side, либо положиться на RTSP server'а re-stamping. Финализируется в W1b3/R3 plan revision.
- **Consumer pipeline fault → re-acquire UX.** Текущая semantics: если preview consumer пайплайн упал, `BranchPipelineHost.Faulted` event приводит к `CapturePipelineHost.OnBranchFaulted` disposal. Operator не получает уведомление через `/api/capture/status` (lifecycle всё ещё считает consumer как `{preview:1}`). Решение: либо expose fault события через `ICaptureLifecycle.Changed`, либо lifecycle force-release'ит handle при fault. Phase 1b: оператор видит "preview не работает" через 409 от `/api/capture/preview`, повторяет acquire через UI. Phase 2: формализовать channel.
- **Cross-instance channel cross-talk.** Inter-element registry process-global. Namespacing через `cam_<hostId>_...` снимает риск, но единый-host-per-process invariant из CLAUDE.md (Source.Host singleton) делает это belt-and-suspenders. Тестовые fixtures с multiple host'ами должны генерировать уникальные channel'ы.

## См. также

- [ADR-0011](0011-shared-source-capture-refcount.md) — ref-counted shared capture lifecycle (revised by this ADR).
- [ADR-0009](0009-audio-layout-enum-with-cyclic-fill.md) — audio matrix layout enum (independent; matrix теперь на consumer side).
- [docs/master-tracker.md](../master-tracker.md) §Blockers / decisions log — Phase 1b: W1b2 valve event-drop bug, motivation для pivot.
- Reference: `D:/Projects/srs/RizoCast/src/RizoCast.GstBridge.Native/src/rizocast_gstbridge_catalog_03.c` lines 474, 585, 829, 860; `docs/implementation/rtsp-output.md` lines 44–66.
