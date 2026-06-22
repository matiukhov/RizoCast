# 0011. Source — единый shared capture pipeline с ref-counted lifecycle (preview + RTSP)

- Date: 2026-05-13
- Status: Accepted (with two partial supersessions). Chain:
  - **Preview subscriber model:** [ADR-0020](0020-preview-explicit-subscribe-unsubscribe.md) on 2026-05-15 replaced the 2 s sliding TTL with explicit subscribe / unsubscribe HTTP endpoints, then [ADR-0021](0021-preview-mjpeg-stream.md) on 2026-05-15 retired the subscribe ceremony entirely — current model is "HTTP `GET /api/capture/preview` MJPEG stream = lifecycle subscription".
  - **Consumer kinds (2026-05-19):** the historical <c>"manual"</c> kind is **removed**. The 2026-05-19 operator session 10:45 (rtsp-0c061fa5) made the failure mode concrete: Receiver was force-killed without calling Source's <c>/runtime/stop</c>, the RTSP TCP socket FIN'd, <c>gst_rtsp_client_close</c> fired, the <c>rtsp</c> refcount went 1→0, but the <c>manual</c> refcount stayed at 1 (from the operator's earlier <c>/start</c>) and the producer never grace-closed. Hardware locked indefinitely. Operator decision: hardware connects ONLY when at least one <c>preview</c> or <c>rtsp</c> consumer is alive; on 1→0 the 15 s grace timer fires; resurrection during the window cancels the timer. <c>/runtime/start</c> is now a passive status endpoint; <c>/runtime/stop</c> kicks active consumers (RTSP + preview) and lets the natural grace path close the producer. See master-tracker.md blockers log 2026-05-19 ("Source manual-kind removal") for the full rewrite. Rest of this ADR — producer 15 s grace, shared producer + per-kind consumer pipelines via inter-elements ([ADR-0015](0015-branch-gating-via-inter-elements.md)), ref-counted lifecycle, demand-driven hardware — remains in force.
- Supersedes (частично):
  - CLAUDE.md §«Архитектурные инварианты» — формулировка «Hardware не открывается на process start или passive status calls. Открытие — только preview/levels или active RTSP media».
  - Изначальный план: «runtime/start = открыть hardware + биндить RTSP; runtime/stop = закрыть» (Phase 1b сценарий).

## Context

Изначальный дизайн Source coupled два события:
1. Открытие hardware (capture device → GStreamer pipeline).
2. Активность RTSP server (listening on mount point).

Оба переключались одной командой `POST /api/runtime/start`. Preview tab задумывался как Phase 1b feature, который «работает только если уже runtime/start» — иначе 409 `preview_unavailable`.

Это создаёт несколько проблем:
- **Операторский UX.** Чтобы посмотреть превью камеры до запуска streaming'а, оператору надо «запустить runtime». Это контр-интуитивно: streaming активен, никто не смотрит, ресурсы заняты.
- **Двойное открытие hardware.** Если бы Preview branch имел свой `mediafoundationsrc` параллельно RTSP branch'у, OS на Windows откажется (MediaFoundation эксклюзивная аренда device на process).
- **Lifecycle спутан с media plane.** Состояние «RTSP server слушает, никто не подключён» неотличимо от «pipeline активна, hardware открыт». Это путает диагностику.

Требования от оператора:
1. Preview tab отдаёт картинку + audio levels с частотой 10 Hz, без явного «start runtime».
2. Если открыт preview и подключается RTSP клиент — никакого второго открытия hardware. Reuse того же pipeline через `tee`.
3. Симметрично: если RTSP клиент уже подключён, оператор открывает Preview tab — подключается к существующему pipeline.
4. Hardware закрывается через **15 секунд** после того, как остался без потребителей (нет preview + нет RTSP клиентов).

## Decision

Source имеет **один shared capture pipeline** с ref-counted lifecycle, независимый от формальных runtime states.

### Pipeline topology

> **Revision 2026-05-14 (PR2).** Initial W1b2 implementation built single shared `tee`-fanout pipeline with valve-gated branches per ADR-0011 §OQ1 (valve был default'ом). Реализация выявила два class of bugs (valve drop=true роняет stream events → caps negotiation fails; GstAggregator-based matrix элементы deadlock'ят на zero-pad PAUSED) — см. [docs/master-tracker.md Blockers / decisions log — Phase 1b](../master-tracker.md). Topology pivot'нул на **inter-element fan-out**: один producer pipeline + N consumer pipelines, связанных через `intervideosink`/`intervideosrc` + `interaudiosink`/`interaudiosrc` (gst-plugins-bad `gstinter.dll`). Полные обоснования + альтернативы — в [ADR-0015](0015-branch-gating-via-inter-elements.md). Эта секция переписана соответственно.

```
PRODUCER PIPELINE (single, owns hardware, always running while consumers > 0):

  mediafoundationsrc / wasapi2src / decklink*src
        │
        ↓
   videoconvert / audioconvert → capsfilter → tee
        │
        ├──────────────────────────────────────────┐
        │ (always-on level tap, audio only)         │ (publish to consumer registry)
        ↓                                          ↓
   queue → level → fakesink              queue → intervideosink channel="cam_<hostId>_video"
                                          queue → interaudiosink channel="cam_<hostId>_audio"
                                                  (max-lateness=100ms, sync=false, async=false)


CONSUMER PIPELINES (one per active consumer kind):

  preview kind:
    intervideosrc channel="cam_<hostId>_video" timeout=2s do-timestamp=true
      → videoconvert → videoscale → videorate(drop-only) → capsfilter(I420,Wp×Hp,10/1)
      → jpegenc(q=60) → appsink

  rtsp kind (built by gst-rtsp-server's RTSP media factory `media-configure` callback):
    intervideosrc channel="cam_<hostId>_video" timeout=2s
      → videoconvert → <encoder> → <rtp pay>
    interaudiosrc channel="cam_<hostId>_audio" buffer-time=20ms latency-time=10ms period-time=10ms
      → audiomixmatrix (per ADR-0009 cyclic fill, per-track instance) → audioconvert
      → capsfilter → <encoder> → <rtp pay>

  (manual kind removed 2026-05-19 — hardware is opened on demand by preview/rtsp only.)
```

Ключевые точки топологии:

1. **Audio levels — pre-matrix, на producer side.** `level` element остаётся на producer'е, всегда работает пока producer up. Channels = `capture.audio.format.channelCount` (физические). Levels endpoint работает независимо от наличия preview/rtsp consumer'ов.
2. **AudioLayout matrix per consumer.** PR2 переносит `audiomixmatrix` с producer side в RTSP consumer pipeline. ADR-0009 cyclic-fill rule unchanged; layout fix'ится при OpenBranch(rtsp). См. [ADR-0009 §Implementation](0009-audio-layout-enum-with-cyclic-fill.md#implementation-phase-1b-pr1-2026-05-14).
3. **Preview не нуждается в audio matrix.** Picture тривиально из intervideosrc; audio levels уже снимаются на producer'е.
4. **Producer-consumer startup race mitigation.** `CapturePipelineHost.OpenAsync` после `GetState(Playing)` ждёт first-buffer probe (one-shot pad probe на `intervideosink.sink`) с 2-second timeout. После этого consumer pipelines могут безопасно стартовать с `intervideosrc timeout=2s` как defence-in-depth.

Изначально producer pipeline в `NULL`, hardware не открыт. Когда появляется первый consumer (`preview` или `rtsp`) — `OpenAsync` поднимает producer в `PLAYING`, потом `OpenBranch(kind)` строит consumer pipeline для `preview` (рrtsp — refcount-only, per-client media owned by gst-rtsp-server). Manual force-open больше нет: hardware management полностью demand-driven по реальным потребителям.

### Preview frame dimensions

`videoscale` target = downscale source resolution с сохранением aspect ratio. Default policy:
- Если source width ≤ 960: preview = source size (no downscale).
- Иначе: preview width = 640, height = `round(640 * source_height / source_width)` (parity-corrected до чётного для JPEG encoder requirements).

Это даёт preview ~640×360 для 1080p 16:9 источника, ~640×480 для 480p 4:3, и т.д. Aspect ratio **всегда** соответствует настроенному video профилю; UI не масштабирует — рисует `<img>` as-is.

### JPEG quality

Preview JPEG используется только для monitoring, не для финального продукта. Aggressive compression: `jpegenc quality=60` (или `idct-method=ifast`). Размер кадра 640×360 @ Q=60 ≈ 25–40 KB; при 10 Hz polling = 250–400 KB/s — приемлемая нагрузка на localhost-loop.

### Consumer registry + lifecycle

Сервис `ICaptureLifecycle` ведёт счётчик consumer'ов:

```csharp
public interface ICaptureLifecycle
{
    Task<IDisposable> AcquireAsync(string consumerKind, string consumerId, CancellationToken ct);
    CaptureLifecycleStatus GetStatus();   // open|closed|grace, consumerCount, breakdown
}
```

- Каждый `AcquireAsync` инкрементирует refcount.
- `Dispose()` на возвращённом handle декрементирует.
- Refcount `0 → 1`: открыть hardware, поднять pipeline в `PLAYING`. Запись в лог.
- Refcount `≥1 → 0`: запустить grace timer на **15 секунд**.
- Если в течение grace timer'а refcount снова `→ ≥1`: timer отменяется, pipeline остаётся в `PLAYING`.
- Если timer истекает в нулевом refcount'е: pipeline → `NULL`, hardware закрывается. Запись в лог.

Grace timer — 15 секунд, **фиксированный константой** в коде (не настройка config'а). Если в будущем понадобится тюнинг — новый ADR.

### Consumer kinds

1. **RTSP session** (`consumerKind="rtsp"`, `consumerId=<rtsp-session-id>`):
   - `gst-rtsp-server` shared media factory автоматически создаёт single underlying pipeline для всех клиентов одного mount point. `OnClientConnect` / `OnClientDisconnect` callbacks хука вызывают `Acquire` / `Release`.
   - Каждая RTSP сессия = одна ссылка. 5 одновременных клиентов = refcount 5.

2. **Preview subscriber** (`consumerKind="preview"`, `consumerId=<subscriptionId>`) — **переопределено в [ADR-0020](0020-preview-explicit-subscribe-unsubscribe.md), 2026-05-15:**
   - Preview tab при монтировании вызывает `POST /api/capture/preview/subscribe { subscriptionId }` — это явный AcquireAsync. На размонтировании / `pagehide` — `POST /api/capture/preview/unsubscribe`. См. ADR-0020.
   - `GET /api/capture/preview` и `GET /api/capture/levels` — pure reads, не трогают lifecycle.
   - Sliding-window TTL и связанный sweeper/poll-based liveness model удалены: операторские Alt-Tab паузы вызывали churn consumer pipeline → crash. Подробности и motivation — в ADR-0020.

### Server-side status

`CaptureLifecycleStatus` shape (доступен через `GET /api/capture/status`):

```json
{
  "pipeline": "open",
  "consumerCount": 3,
  "consumers": { "rtsp": 2, "preview": 1 },
  "graceUntil": null,
  "openedAt": "2026-05-13T10:00:00Z"
}
```

`pipeline` ∈ `"closed" | "open" | "grace"`. Когда `grace`, `graceUntil` — UTC timestamp, до которого pipeline ещё держится; `consumerCount` = 0.

### Runtime state semantics

Старое маппирование «`running` = capture open + RTSP listening» расходится. Новая семантика:

- `idle`: процесс up, config загружен, **RTSP server бинд'нут на mount point и слушает** (setup-time действие, не runtime). Capture pipeline в `NULL`. Нет открытых hardware.
- `running`: capture pipeline в `PLAYING`, hardware открыт. Управляется `ICaptureLifecycle`, **не** API endpoint'ами.
- `failed`: pipeline или RTSP server упали с ошибкой.

`POST /api/runtime/start` и `POST /api/runtime/stop` пересматриваются в Phase 1b:
- `start` → опционально «force-open» (создаёт internal consumer ref `consumerKind="manual"`, который держит pipeline до явного `stop`). Режим «warmup before audience».
- `stop` → принудительно сбрасывает все consumer refs и переводит pipeline в `NULL`. Аварийная stop-кнопка.

Точные семантики финализируются в Phase 1b plan'е и [api.md](../api.md) PR.

### Preview endpoints

В Phase 1a `/api/capture/preview` и `/api/capture/levels` возвращают 409 `preview_unavailable` (media plane не реализован). В Phase 1b:

- `GET /api/capture/preview` → `image/jpeg` snapshot последнего raw video frame из appsink. Header `X-Preview-Generated-At: <iso>`. Каждый poll — отдельная HTTP request, никакого streaming.
- `GET /api/capture/levels` → `application/json`. Levels снимаются с **физических каналов hardware**, до AudioLayout matrix fill — это диагностика реального источника, а не post-fill артефактов:
  ```json
  {
    "generatedAt": "...",
    "sourceChannelCount": 2,
    "channels": [
      { "index": 0, "label": "L", "peak": -8.4, "rms": -18.1 },
      { "index": 1, "label": "R", "peak": -9.1, "rms": -19.0 }
    ]
  }
  ```
  `sourceChannelCount` = `capture.audio.format.channelCount`. `channels[]` длиной равной этому числу, в порядке вывода capture device. `label` — позиция в стандартном layout по правилу: 1ch=`["M"]`, 2ch=`["L","R"]`, 6ch=`["L","R","C","LFE","Ls","Rs"]`, 8ch=`["L","R","C","LFE","Ls","Rs","Lb","Rb"]`. Для других значений (3/4/5/7) — `["ch1","ch2",…]` (индексные подписи).

Оба endpoint'а триггерят consumer slot lifecycle (см. выше).

## Consequences

- **Operator UX упрощается:** Preview tab «just works» — открыл, увидел картинку, прыгают levels. Не надо «нажать Start».
- **Один code path для media:** preview и RTSP делят буквально один pipeline. Bug в одном чинит другой.
- **Hardware contention решена by-design:** OS видит одно открытие capture device.
- **Pipeline materialized только если кому-то нужно:** ресурсы (CPU, NVENC, USB bandwidth) не жгутся вхолостую.
- **15s grace** покрывает кейс «оператор переключился между Preview и Settings табами на секунду» — pipeline не перезапускается.
- **Diagnostic visibility:** `CaptureLifecycleStatus` показывает оператору, что именно держит pipeline.
- **Runtime state machine упрощается:** transitions реже, потому что capture lifecycle отделён от runtime state.
- **Cost:** реализация tee fanout + ref-count + grace timer — нетривиальный объём кода в Phase 1b. Manual проверка через UI Preview обязательна перед закрытием Phase 1b. (Sliding-window preview TTL заменён explicit subscribe/unsubscribe в [ADR-0020](0020-preview-explicit-subscribe-unsubscribe.md).)

## Phase scope

- **Phase 1a:** **не** реализуется. Capture не открывается, runtime/start = 501, preview endpoints = 409. ADR существует как фиксация дизайна.
- **Phase 1b:** реализуется целиком — `ICaptureLifecycle`, shared pipeline с tee, два consumer kinds, grace timer, Preview tab в SourceAdminClient, preview/levels endpoints.

## Open considerations (Phase 1b plan)

- **`POST /api/runtime/start/stop` финальная семантика:** force-open consumer? Или endpoint удаляется?
- **RTSP server listening lifecycle:** всегда listening с старта процесса, или включается отдельно? Default: всегда (после Phase 1b boot).
- **Динамический attach/detach branch'ей** vs **всегда-attached с `valve`:** **Resolved 2026-05-14 (PR2).** Оба варианта оказались негодны: valve в GStreamer 1.24 роняет stream events (caps), всегда-attached branches тратят CPU на encoder вхолостую. Принят третий путь — inter-element fan-out (один producer + N consumer pipelines, gst-plugins-bad `gstinter.dll`). См. [ADR-0015](0015-branch-gating-via-inter-elements.md).
- **Preview frame rate cap:** server-side ограничение JPEG генерации (например, не чаще чем 15 fps), даже если UI poll'ит чаще. Phase 1b decision.
- **Multi-operator preview:** несколько Preview tab'ов одновременно → несколько `subscriptionId` → несколько refs. Explicit subscribe/unsubscribe model (ADR-0020) поддерживает естественно.

## См. также

- [CLAUDE.md §Архитектурные инварианты](../../CLAUDE.md) — инвариант про demand-driven hardware open обновлён в этом PR.
- [technical-design-document.md §Data Flow](../../technical-design-document.md) — Source data flow обновлён.
- [api.md](../api.md) — endpoint spec для preview/levels.
- [runtime-states.md](../runtime-states.md) — семантика `running` (capture lifecycle отделён).
- [ux/source-admin.md](../ux/source-admin.md) — Preview tab spec.
- ADR-0003 (shared rtspsrc + tee на Receiver — концептуально симметрично, но Receiver-сторона).
