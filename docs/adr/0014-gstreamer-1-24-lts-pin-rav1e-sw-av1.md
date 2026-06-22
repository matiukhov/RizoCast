# 0014. GStreamer 1.24.x LTS pin + rav1e SW AV1 substitution

- Date: 2026-05-14
- Status: Version-pin superseded by [ADR-0052](0052-gstreamer-runtime-1-29-line.md) (2026-06-01 — runtime moved to the 1.29.x line). The **rav1e SW-AV1 substitution** decided here remains in force (rav1enc is still the bundled software AV1 encoder; SVT-AV1 is still absent from the upstream MSVC bundle).

## Context

[ADR-0013](0013-portable-distribution-windows-x64.md) зафиксировала curated portable bundle, но в момент написания референс-машиной был dev-install 1.29.1 (preview). Дальнейшее тестирование выявило два независимых факта, требующих явной фиксации в отдельном ADR.

### Факт 1 — 1.29.x ломает video capture на Windows

`gstdirectshow.dll` из 1.29 preview грузится `gst-inspect`-ом без ошибок, но `dshowdeviceprovider` enumerates **ноль** video devices. Verified 2026-05-14: на test-машине event 4105 (`logs/logs-*.log`) показывает `directshow=0` подряд с event 4103, в котором `dshowdeviceprovider` присутствует в feature-list. Поведение наблюдается на двух разных Windows 11 machines с разным video hardware. Issue не воспроизводится на 1.24.x LTS. Upstream Tracker — отсутствует на момент решения; поведение специфичное под 1.29.0/1.29.1 preview series.

DirectShow source — единственный путь к non-MediaFoundation video capture devices в RizoCast (см. ADR-0011 §capture). Без него Phase 1a discovery теряет половину типичных USB camera'ок (любая, у которой драйвер не выставляет Media Foundation transform). Это блокирующая регрессия.

### Факт 2 — upstream MSVC build 1.24.x не содержит SVT-AV1

Полная installation GStreamer 1.24.13 MSVC x86_64 (`gstreamer-1.0-msvc-x86_64-1.24.13.msi` + `gstreamer-1.0-devel-msvc-x86_64-1.24.13.msi`) **не** включает:

- `gstsvtav1.dll` (plugin) — отсутствует в `lib\gstreamer-1.0\`.
- `SvtAv1Enc.dll` (library) — отсутствует в `bin\`.

Вместо них upstream MSVC distribution ships **rav1e** (Rust-based AV1 encoder, gst-plugins-rs):

- `gstrav1e.dll` — plugin (`rav1enc` element factory).
- Self-contained, transitive deps только GStreamer core + GObject.

1.29.1 dev-install шёл с SVT-AV1, отсюда исходное предположение ADR-0013 §Self-check / MUST-tier и `CanonicalEncoders` в CodecMapBuilder. После переключения на 1.24.x LTS этот ассампшн ломается.

### Альтернативы

- **Source SVT-AV1 separately** — build/obtain `SvtAv1Enc.dll` + `gstsvtav1.dll` против 1.24.x ABI outside upstream installer, копировать в bundle. Отвергнуто: вводит non-trivial external dependency, которую нужно пересобирать при каждом GStreamer-bump'е, увеличивает supply-chain surface, не оправдывается выгодой (rav1e функционально эквивалентен в роли SW AV1 fallback).
- **Drop SW AV1 fallback entirely** — полагаться только на hardware AV1 (`nvav1enc`/`qsvav1enc`/`mfaomav1enc`). Отвергнуто: target machines без AV1-capable GPU теряют primary codec; противоречит ADR-0004 §AV1+Opus primary.
- **Стянуть SVT-AV1 из 1.29-нативной installation и положить рядом** — отвергнуто по аналогии с первым пунктом плюс потенциальные ABI несовместимости (gst-plugins-bad split, GObject vtable layout).
- **Откатить версию обратно на 1.29.1** — отвергнуто из-за Факта 1.

## Decision

### 1. Pin GStreamer на 1.24.x LTS

`build/publish-source.ps1` после resolving `$gstRoot` проверяет `gst-inspect-1.0 --version` и `throw`ает если major.minor ≠ 1.24. Минорный patch-bump (1.24.13 → 1.24.14) разрешён без code-change, потому что 1.24 — LTS line и патчи остаются ABI-binary-compatible с `GstSharpBundle 1.24.3-preview6` (см. ADR-0012).

Версия pin'а — это **floor / ceiling одновременно** на minor level: ни 1.22, ни 1.26+ не принимаются. Когда upstream stable line подойдёт к смене (например на 1.26 LTS после resolution dshow-регрессии или вообще другого Long-Term branch), pin двинется явным новым ADR с обновлёнными whitelist'ами и self-check'ом.

### 2. rav1e заменяет SVT-AV1 как bundled SW AV1 encoder

- **CodecMapBuilder.CanonicalEncoders[VideoAv1]** — `["nvav1enc", "qsvav1enc", "rav1enc"]`.
- **GstEncoderProber.CanonicalElements** — `("rav1enc", ProbeCategory.VideoAv1)` вместо svtav1enc.
- **publish-source.ps1 `$PluginFiles`** — `gstrav1e.dll` вместо `gstsvtav1.dll`. `SvtAv1Enc.dll` удалён из `$PluginLibFiles`; rav1e — self-contained.
- **publish-source.ps1 `$MustPlugins`** — `rav1enc` вместо `svtav1enc`.

Hardware AV1 (nvav1enc/qsvav1enc/mfaomav1enc) остаётся приоритетным per ADR-0013 default-pick rule. rav1e — software fallback, который CodecMapBuilder выбирает только если все HW варианты `unavailable`. Поведение `encoder_unavailable` fail-fast (ADR-0004) сохраняется: silent substitution запрещён, оператор всё равно выбирает явно через UI.

### 3. d3d12 / d3dshader не bundle'ятся

`gstd3d12-1.0-0.dll` + `gstd3dshader-1.0-0.dll` (core libs) и `gstd3d12.dll` (plugin) — 1.26+ only, отсутствуют в 1.24.x install. Удалены из `$RuntimeBinFiles` и `$PluginFiles`. D3D12-based acceleration paths (Windows 11 zero-copy capture/encode) — out-of-scope до перехода на следующий LTS line, который позволит их добавить.

`gstd3d11.dll` + `gstd3d11-1.0-0.dll` остаются — D3D11 path в 1.24 функционален и нужен nvcodec / mediafoundation transitively.

### 4. Naming drift в whitelist

Upstream MSVC 1.24.x именует:

- `libxml2-*.dll` (не `xml2-*.dll`)
- `libx264-*.dll` (не `x264-*.dll`)

Pattern'ы в `$SupportLibFiles` / `$PluginLibFiles` обновлены. `srt.dll` (Secure Reliable Transport, отдельная от SRTP) **не** shipped в 1.24.x MSVC bundle; SRT egress — future scope (если/когда понадобится publish'ить SRT, добавлять через новый ADR).

## Consequences

### Что это даёт

- **Bundle на 1.24 LTS строится с упомянутого dev-install'а без ручного sourcing'а внешних библиотек.** Один installer для оператора, один publish script для builder'а.
- **DirectShow capture работает.** Phase 1a discovery enumerate'ит USB-камеры через DirectShow path, как и задумано в ADR-0011.
- **ABI-aligned с GstSharpBundle 1.24.3-preview6.** Меньше риск runtime crashes от GObject vtable mismatch.
- **rav1e — активно сопровождаемый AV1 encoder в gst-plugins-rs.** Upstream releases стабильны, плагин входит в LTS-branch.

### Чем платим

- **Software AV1 encoding скорее всего медленнее SVT-AV1** на одинаковом hardware (rav1e реализован в Rust, не имеет SIMD-оптимизаций уровня SVT-AV1 для всех target preset'ов). Mitigated: SW AV1 — last resort fallback; на target machines с современным GPU primary path — nvav1enc/qsvav1enc/mfaomav1enc. Если SW AV1 окажется bottleneck'ом в реальных deployments, пересмотр через future ADR (повторное рассмотрение SVT-AV1 sourcing'а или drop'а SW AV1 fallback).
- **D3D12 acceleration отложена.** На Windows 11 машинах с D3D12-capable GPU мы не используем zero-copy paths, которые предоставляет 1.26+. Mitigated: D3D11 paths функциональны для всех target encoders.
- **Phase 1a evidence (master-tracker E3 smoke) частично устарел.** В нём упомянут `svtav1enc` как наблюдавшийся encoder; это historical-record dev-машины 1.29.1. После update'а кода `svtav1enc` уже не пробится; rav1e — да. Master-tracker не редактируется задним числом (CLAUDE.md doc-protocol "коммит объясняет почему сейчас"); следующая prefetch detection run перезапишет hardware-map.json с rav1enc и это станет новым ground truth.

### Инварианты

- `gst-inspect-1.0 --version` major.minor строго `1.24` — версионный gate в publish-source.ps1 (line ~360). Любая попытка собрать против 1.22 / 1.26 / 1.29 — `throw` и publish exit 1.
- `rav1enc` входит в MUST-tier self-check. Bundle без работающего rav1enc — publish fail.
- d3d12 plugin/lib **запрещено** добавлять в whitelist до явного pin-bump'а: подсунутый из соседней 1.26 installation поломает ABI (linker imports на 1.26 GstD3DShader vtable).

### Влияние на TDD/docs

- ADR-0013 §Self-check tiers (MUST-tier list) — упоминание svtav1enc становится историческим. См. перекрёстную ссылку в этом ADR.
- ADR-0013 §Whitelist principle — список $PluginLibFiles упоминал SvtAv1Enc; ditto historical.
- `docs/hardware-detection.md` §encoder set — `rav1enc` вместо `svtav1enc`.
- `docs/contracts.md` §codec-map example — `rav1enc` вместо `svtav1enc`.
- `docs/ux/source-admin.md` mockup — `rav1enc` вместо `svtav1enc`.
- `docs/phases/phase-1a-plan.md` §E3 encoder list — `rav1enc` вместо `svtav1enc`.
- `technical-design-document.md` §dependencies — `rav1enc` вместо `svtav1enc`.
- `docs/adr/0012-...md` — упомянут `svtav1enc` в списке plugins (historical context preserved per append-only rule).
- `docs/master-tracker.md` E4 — описание canonical-order упоминало `svt/x264`; теперь `rav1e/x264`. E3 evidence (dated 2026-05-13 smoke) — historical, не редактируется.

См.: [ADR-0004](0004-codecs-av1-opus-primary-h264-aac-fallback.md) (codec presets), [ADR-0012](0012-gstreamer-sharp-acquisition-via-nuget.md) (GstSharpBundle 1.24.3-preview6 ABI), [ADR-0013](0013-portable-distribution-windows-x64.md) (portable bundle layout — version/plugin specifics уточнены здесь), `build/publish-source.ps1`, `src/RizoCast.Source/Capture/CodecMapBuilder.cs`, `src/RizoCast.Source/Capture/GstEncoderProber.cs`.
