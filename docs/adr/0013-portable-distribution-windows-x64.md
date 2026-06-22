# 0013. Portable distribution для Windows x64

- Date: 2026-05-14
- Status: Accepted (§Decision item 5 «Fail-fast verification» + §Self-check tiers superseded by [ADR-0034](0034-remove-post-publish-gst-inspect-self-check.md) 2026-05-28 — post-publish `gst-inspect` self-check убран; curated-whitelist + per-file copy fail-fast остаются)

## Context

[ADR-0012](0012-gstreamer-sharp-acquisition-via-nuget.md) зафиксировала, что managed-биндинги (`GstSharpBundle 1.24.3-preview6`) приходят через NuGet, а native GStreamer 1.24+ — operator-provisioned (system-wide MSVC MSI, `gst-inspect-1.0` на PATH, verified `build/check-prereqs.cmd`). Тот же ADR §Decision явно оставил окно: *«Publish scripts (when they land) bundle the system GStreamer runtime/plugins.»*

CLAUDE.md §Build/publish описывал гипотетические `publish-source.bat` / `publish-receiver.bat`, но скриптов до сих пор не было. Phase 1a (Discovery & config UI) завершена и упирается в operator gate; Phase 1b откроет media plane (RTSP, `dashsink2`, encoders), и наличие portable distribution к этому моменту необходимо как минимум для evaluation сторонними людьми, не желающими ставить системный GStreamer.

Оператор сформулировал требования:

1. **Win x64 only.** Linux/macOS — отдельной историей в будущих ADR.
2. **Pre-installed .NET 10** на target машине. Framework-dependent publish (без bundled .NET) экономит ~70 MB и упрощает security-updates.
3. **Никаких MSI / network downloads.** GStreamer-биты собираются с dev-машины, на которой уже стоит официальный MSVC build, через переменную `GSTREAMER_1_0_ROOT_MSVC_X86_64`.
4. **Curated whitelist, не wholesale copy.** Полная установка GStreamer 1.29.1 на dev-машине занимает ~2 GB / 417 DLL'ей; в bundle нужно только то, что RizoCast реально использует. Цель — порядка 100 MB.
5. **Fail-fast verification.** После copy скрипт должен прогнать `gst-inspect-1.0` против всех критических плагинов в bundled-окружении (с пинами PATH/GST_PLUGIN_PATH_1_0). Если хоть один MUST-tier плагин не загружается из-за пропущенной transitive DLL — publish падает.

Альтернативы, которые отвергнуты:

- **`GstSharpBundle.Windows.X64`** — companion NuGet с native runtime'ом. ADR-0012 уже отверг этот путь: plugin coverage недокументирован, нет `dashsink2`, `gst-rtsp-server`, NVENC AV1. Решение в силе.
- **Wholesale `xcopy <root>\bin\*.dll`** — простой однострочник, но даёт 400+ MB на bundle и затягивает GTK4 / Cairo / accesskit / pango — компоненты, которые RizoCast не использует. Disk footprint обзора для пользователя — серьёзный минус, плюс лишний LGPL-объём, который нужно сопровождать в LICENSES.
- **Dependency-walk** (`dumpbin /imports` → транзитивное замыкание) — устраняет ручной maintenance whitelist'а, но требует наличия VS Build Tools на сборочной машине и менее аудируемый результат (новый плагин может неожиданно потянуть Cairo через цепочку, и мы об этом узнаем только из размера output'а).
- **Empirical (`procmon` логирование загруженных DLL)** — самый точный список, но требует, чтобы реальный media-pipeline проходил по всем веткам кода. До Phase 1b RTSP/RTP/DASH ветки не существуют, так что метод неприменим прямо сейчас.

Выбран **explicit curated whitelist** в PowerShell скрипте + post-copy `gst-inspect-1.0` self-check как safety net.

## Decision

### Layout

```
publish/source/
├── Source.Host.exe                   # framework-dependent apphost
├── Source.Host.dll / .pdb / .deps.json / .runtimeconfig.json
├── RizoCast.Source.dll, RizoCast.Contracts.dll
├── GstSharpBundle.dll                # managed bindings (NuGet, ADR-0012)
├── appsettings.json
├── wwwroot/admin/...                 # Vite build SourceAdminClient
├── BUILD-INFO.txt                    # stamp: source-gst-root, version, UTC build time
├── LICENSES/
│   ├── LGPL-2.1.txt
│   └── README.txt                    # точная версия GStreamer + relinking instructions
├── run.bat                           # convenience launcher (не gate)
└── runtime/
    ├── bin/                          # ~58 DLL: gstreamer core, GLib, support, FFmpeg suite, gst-inspect-1.0.exe
    └── lib/gstreamer-1.0/            # ~37 plugin DLL: только используемые элементы
```

Размер итогового bundle на эталонной dev-машине (GStreamer 1.29.1): **87 MB / 133 файла**. Это плотина сверху; реальные числа будут плавать в пределах ±20 MB с upstream-обновлениями soversion'ов libffi/libav/openssl.

### Whitelist principle

Список DLL'ей живёт в `build/publish-source.ps1` как четыре массива:

- `$RuntimeBinFiles` — core gstreamer-X-1.0-0.dll + media subsystem libs (gstvideo, gstaudio, gstrtp, gstrtsp, gstrtspserver, gstdash-helpers, gstd3d11/d3d12/cuda для GPU acceleration).
- `$SupportLibFiles` — GLib stack (glib/gobject/gio/gmodule) + low-level (libffi, libintl, libiconv, libpcre, zlib, orc, libxml, openssl, srt/srtp). Versioned entries используют wildcards (`ffi-*.dll`).
- `$PluginLibFiles` — upstream encoder libraries (x264, opus, SvtAv1Enc, FFmpeg avcodec/avformat/avutil/avfilter/swresample/swscale).
- `$PluginFiles` — GStreamer plugin DLL (`gstcoreelements.dll`, `gstmediafoundation.dll`, `gstnvcodec.dll`, `gstrtp.dll`, `gstrsrtp.dll` — отдельный Rust-plugin для AV1 RTP, `gstdash.dll`, `gstisomp4.dll`, `gstisobmff.dll`, `gstmatroska.dll`, ...).

Каждый файл whitelist'а закомментирован источником вызова — какие GStreamer элементы он предоставляет / для какого RizoCast use-case. Это требование Code commentary conventions из CLAUDE.md.

### Discovery (runtime side)

`GstRuntime.EnsureInitialized` (`src/RizoCast.Source/Capture/GstRuntime.cs`) теперь:

1. Probe `AppContext.BaseDirectory\runtime\bin\gstreamer-1.0-0.dll` через `File.Exists`.
2. Если найден — programmatically настраивает env vars *до* `Gst.Application.Init`:
   - `PATH` prepend `runtime\bin` (для native DLL resolution).
   - `GST_PLUGIN_PATH_1_0 = runtime\lib\gstreamer-1.0` (явный plugin search path).
   - `GST_PLUGIN_SYSTEM_PATH_1_0 = ""` (пустая строка, не unset, чтобы блокировать fallback scan на пути dev-машины).
3. Логирует mode (`portable` / `operator-provisioned`) на info level в одном LogRecord с `gstreamerVersion`.

Probe по `File.Exists` (а не PInvoke) обязателен: любой native call к GStreamer уже резолвит imports против process `PATH`, что побеждает наш future prepend.

### Self-check tiers

`build/publish-source.ps1` после copy запускает bundled `gst-inspect-1.0.exe` против двух наборов плагинов с PATH/GST_PLUGIN_PATH сжатыми до bundle + `SystemRoot\System32`:

- **MUST-tier** — без них RizoCast не работает на target машине вообще: queue/tee/fakesink, video/audiotestsrc, videoconvertscale, audioconvert/resample, h264parse, av1parse, aacparse, opusparse, x264enc, opusenc, avenc_aac, svtav1enc, rtph264pay/depay, rtpopuspay/depay, rtpmp4apay/depay, rtpav1pay/depay, rtspsrc, mp4mux, matroskamux, dashsink, dashmp4mux, level. Любой неудачный — `throw` и publish exit 1.
- **SHOULD-tier** — vendor-specific hardware-accel encoders (nvav1enc, nvh264enc, qsvav1enc, qsvh264enc, mfh264enc, mfaacenc, mfvideosrc, wasapi(2)src). Отсутствие — warn, не fail. Конкретный MSVC GStreamer build может не содержать QSV AV1, например (на эталонной dev-машине 1.29.1 это так).

Граница MUST/SHOULD проведена так: если плагин отсутствует, codec map просто покажет его `unavailable` без падения pipeline. Hardware probing у нас уже разделяет `plugin_missing` от `state_change_failed` (см. `GstEncoderProber.cs`), так что для SHOULD-плагинов отсутствие на ранней стадии = тот же результат, что отсутствие на стадии probing.

### `run.bat`

Convenience-скрипт, который mirrorит env-настройку из `GstRuntime`:

```bat
set PATH=%~dp0runtime\bin;%PATH%
set GST_PLUGIN_PATH_1_0=%~dp0runtime\lib\gstreamer-1.0
set GST_PLUGIN_SYSTEM_PATH_1_0=
"%~dp0Source.Host.exe" %*
```

Не обязателен для запуска (двойной клик по `Source.Host.exe` тоже работает — `GstRuntime` сам настраивает env), но полезен:

- Когда оператор хочет phys-launchать child tool в той же среде (`runtime\bin\gst-inspect-1.0.exe`).
- Когда `Source.Host.exe` запускается через Task Scheduler / `sc.exe create` и нужно явное окружение.
- Как fallback, если будущая правка `GstRuntime` сломает self-discovery — `run.bat` продолжит работать.

### Что НЕ в csproj

`RuntimeIdentifier`, `SelfContained`, `PublishSingleFile` **не** прописаны в `Source.Host.csproj`. Скрипт передаёт их на командной строке `dotnet publish`. Причины задокументированы в csproj-комментарии: pin в csproj сломал бы dev-workflow (`dotnet run` начал бы класть output в `bin/Debug/net10.0/win-x64/`), и default'ы SDK уже совпадают с нужными.

Запрет на `PublishSingleFile=true` — фундаментальный: extraction перемещает EXE в `%TEMP%`, что ломает `AppContext.BaseDirectory`-relative discovery `runtime/` папки.

## Consequences

### Что это даёт

- **Operator zero-install path:** скопировал `publish/source/` на target машину с .NET 10 — запустил `Source.Host.exe` — работает. Нет MSI, нет PATH-фиксации, нет `runas` для системных env vars.
- **Hermetic publish:** ни одного network call в процессе. Полная воспроизводимость на dev-машине с фиксированной GStreamer-версией.
- **Audit-friendly whitelist:** в одном скрипте на 480 строк перечислены все DLL'и с обоснованием. Diff между bundle-вариантами читается мгновенно.
- **Self-check как safety net:** забытая transitive DLL → publish fail с именем missing плагина, а не загадочный `DllNotFoundException` через две недели у оператора.
- **Dev-workflow не сломан.** `GstRuntime` falls back на operator-provisioned mode, если `runtime/` папки нет — `build/dev.cmd` продолжает работать без изменений против системного GStreamer.

### Чем платим

- **Версия GStreamer не pin'ится в коде** — это копия с dev-машины. Если в dev-окружении обновится с 1.29 на 1.30, новый publish захватит 1.30. Mitigated: `BUILD-INFO.txt` и `LICENSES/README.txt` в bundle содержат точную версию (`gst-inspect-1.0 --version`); operator diagnostics сразу видят, что внутри. Реальный pin (например через `GSTREAMER_PINNED_VERSION` env var с проверкой в начале скрипта) — future ADR, когда множественность dev-машин станет актуальной.
- **Whitelist требует maintenance.** Новый плагин в Phase 1b/2 — добавить в `$PluginFiles` и (если применимо) в `$MustPlugins`. Mitigated: self-check ловит забытое — если кто-то использует плагин из кода, не добавив в whitelist, тесты Phase 1b упадут с `DllNotFoundException`, а dev'у будет ясно, что делать.
- **Bundle привязан к exact GStreamer ABI.** Если оператор подменит `runtime/lib/gstreamer-1.0/gstcoreelements.dll` на DLL от другой версии — поведение undefined. Это generic ограничение GStreamer plugin ABI; решается тем, что bundle — атомарная единица.
- **LGPL-2.1 redistribution stance.** Mitigated: `LICENSES/LGPL-2.1.txt` + `LICENSES/README.txt` со ссылкой на upstream sources gstreamer.freedesktop.org. Сами DLL'и копируются unmodified, что удовлетворяет requirement on retransmission.

### Инварианты

- `runtime/` папка — **сосед** `Source.Host.exe`. Нельзя переместить её отдельно: discovery идёт через `AppContext.BaseDirectory`. Single-file publish запрещён по той же причине.
- `GST_PLUGIN_SYSTEM_PATH_1_0` всегда пустая строка в portable mode, не unset. Unset re-enable'ит compile-time fallback пути (захардкоженные в gstreamer-1.0-0.dll), что в bundle на foreign машине = пустые пути в лучшем случае, чужой системный GStreamer в худшем.
- Whitelist в `build/publish-source.ps1` — single source of truth для bundle contents. Не делать параллельных списков (sketch DLL, copy-paste фрагменты) в других местах.

### Влияние на TDD/docs

- `CLAUDE.md` §Build / publish — раздел "ожидаемое, ещё не реализовано" заменён ссылкой на этот ADR + скрипт. Phase 3 теперь "operational hardening" (CI integration, code signing, MSIX upgrade), а не greenfield packaging.
- `build/check-prereqs.cmd` остаётся как dev-prereq check (operator-provisioned mode). На portable target машине prereq check — это сам self-check внутри publish-source.ps1; на target ничего больше проверять не нужно (всё уже копировано/проверено в момент publish).
- `docs/master-tracker.md` — новая строка в blockers/decisions log с датой 2026-05-14.

См.: [ADR-0001](0001-gstreamer-sharp-no-native-bridge.md) (managed-only bridge), [ADR-0011](0011-shared-source-capture-refcount.md) (capture pipeline lifecycle), [ADR-0012](0012-gstreamer-sharp-acquisition-via-nuget.md) (NuGet bindings + system runtime, теперь дополнено portable-mode), `build/publish-source.ps1`, `src/RizoCast.Source/Capture/GstRuntime.cs`, `src/Source.Host/Source.Host.csproj`, CLAUDE.md §Build/publish.
