# 0010. Config: операторный trust, без schema validation и revision

- Date: 2026-05-13
- Status: Accepted
- Supersedes (частично):
  - CLAUDE.md §«Архитектурные инварианты» — fail-fast «Invalid config → громкая ошибка» и «Config writes — full-document с revision; stale/invalid не мигрирует».
  - [contracts.md](../contracts.md) §«Общие правила» — все пункты про revision check, validation, config_invalid, и validity tiers.
  - [error-catalog.md](../error-catalog.md) — коды `config_invalid`, `config_revision_mismatch`, `config_unsafe_path`.
  - [api.md](../api.md) — `POST /api/config/validate`, 400/409 responses на `PUT /api/config`.

## Context

Изначальный design предполагал:
- **Save-time schema validation** (`SourceConfigValidator`): диапазоны, enum'ы, регулярки, safe-paths. Invalid → 400 `config_invalid`.
- **Revision protection**: full-document write с monotonic `revision`; stale revision → 409 `config_revision_mismatch`. Это защищало от concurrent edits и stale-UI.
- **`POST /api/config/validate`** — диагностический endpoint для UI preview без сохранения.

Реальность Phase 1a:
- Source binds на 127.0.0.1, auth disabled. Concurrent operators отсутствуют by design.
- Оператор редактирует config через SourceAdminClient, который сам же показывает ему все поля. Никакого «второго клиента» нет.
- Schema validation в UI (zod) и на сервере дублируют друг друга и friction-генерируют work для каждого нового поля контракта.
- Save UX становится сложнее: оператор должен понимать revision number, разруливать конфликты, видеть inline-маркеры. Это overkill для single-machine deployment.

## Decision

**Config validation вырезается полностью** — и из UI, и из сервера. **Revision вырезается полностью**.

Сервер:
- `PUT /api/config` принимает любой JSON, который десериализуется в `SourceConfig` тип. Тип всё ещё закрытый — unknown поля игнорируются System.Text.Json (default behavior), неподходящие типы (например, string вместо int) приводят к 500 от десериализатора. Это **structural** контракт, не **semantic** validation. Никакого `SourceConfigValidator`. Никаких ranges/regex/enum checks.
- На успех — 200 `{}` (revision из ответа удалён).
- На сериализационную ошибку (malformed JSON, тип не подходит) — 500 `internal_error` с минимальным сообщением. Это редкий путь.
- `POST /api/config/validate` удалён.
- `revision` поле в `source.config.json` отсутствует. Сервер просто перезаписывает файл атомарно (write to `.tmp` → `File.Replace`).

Клиент (SourceAdminClient):
- Save = `PUT /api/config` + toast «Saved». Никаких inline-маркеров полей, никакого баннера ошибок.
- zod-схемы для UI сохраняются только как **TypeScript-типы** (через `z.infer`), но `safeParse`/`parse` на submit **не** вызывается. Форма доверяет тому, что ввёл оператор.
- Конфликт `config_revision_mismatch` — отсутствует (revision'а нет).

**Что остаётся:**
- **Runtime preflight** на `POST /api/runtime/start` (Phase 1b): проверка, что выбранный `encoder.video.element` есть в codec map, что capture device IDs резолвятся в hardware map. Это **не** schema validation — это runtime resource availability. Коды `config_not_runnable`, `encoder_unavailable`, `capture_device_missing` сохраняются.
- **Runtime state gate** `config_write_locked` на `PUT /api/config` в состояниях `starting/running/stopping` — это safety против race conditions с активной pipeline, не валидация.
- **Load-time fail-fast**: при старте процесса, если файл config'а не десериализуется (битый JSON, несовместимая структура), процесс падает. Без миграции, без скрытых fallback'ов. Это **structural** integrity, не **semantic**.
- **Hardware/encoder fail-fast** инварианты (CLAUDE.md): `encoder_unavailable`, `hardware_detection_failed`, missing GStreamer plugin, и т.д. — сохраняются.

## Consequences

- Битый config (например, `port: 99999`, `bitrate: -100`, `audio.layout: "9x9"`) **сохраняется** без возражений. Pipeline упадёт при `runtime/start` (Phase 1b) — это и будет «громкая ошибка».
- Оператор полностью отвечает за корректность значений. SourceAdminClient помогает через структурированные dropdown'ы (catalog-driven), но не блокирует ручной ввод.
- Code volume уменьшается: `SourceConfigValidator` не пишется, ~25 unit tests не нужны, валидационные тесты в integration suite не нужны, UI inline-error logic вырезается.
- Phase 1a-блоки в плане упрощаются: **B2 (Config validator TDD) удаляется целиком**. B1, C1, C2 урезаются по revision/validity-tiers.
- Diagnostic loop меняется: «настроил → save → попробовал start → увидел error code» вместо «save рассказал, что не так». На single-operator local-only setup это нормальный workflow.
- `revision` нет в JSON shape. Snapshot tests в B1 обновляются.
- Атомарность write остаётся: `.tmp → File.Replace` (защита от write-mid-crash), потому что это **integrity**, не validation.

## Связанные изменения (PR scope)

- [CLAUDE.md](../../CLAUDE.md) — две строки в §«Архитектурные инварианты» переписаны.
- [contracts.md](../contracts.md) — Общие правила, поле revision, секция Validity tiers удалены.
- [error-catalog.md](../error-catalog.md) — три кода удалены.
- [api.md](../api.md) — PUT /api/config упрощён, validate endpoint удалён.
- [runtime-states.md](../runtime-states.md) — allowed operations матрица очищена от `config_revision_mismatch`/`config_invalid`.
- [ux/source-admin.md](../ux/source-admin.md) — Save UX переписан.
- [phases/phase-1a.md](../phases/phase-1a.md), [phases/phase-1a-plan.md](../phases/phase-1a-plan.md), [master-tracker.md](../master-tracker.md) — B2 удалён; B1/C1/C2/F3/H3 обновлены.

## Open considerations

- **Concurrent editing.** Если в будущем (Phase 3?) появится remote management или multi-operator scenario, придётся вернуть revision или внедрить optimistic concurrency через ETag. Это будет новый ADR, не возврат к этому.
- **Power-user errors.** Оператор может ввести port=70000 и pipeline упадёт при start. Это считается acceptable; UI должен делать numeric inputs с подсказкой допустимого диапазона как hint, но не блокировать сохранение.
