# RTSP Basic-Auth — Detailed Plan (follow-on workstream)

> Авторитетный how-to для follow-on workstream «RTSP basic-auth (логин/пароль на mount-точку Source)».
> Не фаза — отдельный workstream (как `ll-dash-rework-plan.md` / `receiver-device-mount-ingest-plan.md`); статус трекается в этом файле (нет master-tracker записи до старта).
> Исполнять через `rizocast-phase-implementation` (поверх superpowers:subagent-driven-development / executing-plans).
> Создано: 2026-06-23. Спецификация согласована в чат-сессии 2026-06-23.

## Engineering charter

> Каждый блок исполняется как Superpowers AI Engineer. Применимые правила скопированы в шапку блока.
- **Resource efficiency / native lifecycle.** Каждый GstMiniObject (token, permissions), полученный transfer-full, освобождается `MiniObjectUnref` после того, как принимающий API взял свой ref (`set_auth`/`add_basic`/`set_permissions` = transfer-none). Строка из `gst_rtsp_auth_make_basic` — transfer-full `gchar*`, освобождается `g_free`. Никаких утечек на recycle-пути (`DetachAndTearDown` уже освобождает `_auth`/`_tlsCert` в порядке server→auth→cert — basic-token живёт внутри `_auth`, отдельного хранения не требует).
- **Streaming correctness.** Basic-auth — control-plane (DESCRIBE/SETUP 401 handshake); не трогает PTS/DTS/payloaders/keyframe-gating. Любой код этого workstream'а **не должен** менять launch-строки device/passthrough factory (кроме permission-attach, который и так per-factory).
- **Security (first-class acceptance).** Пароль НИКОГДА не попадает в `logs/*.log`, RTSP session-log, launch-строку Receiver-лога дословно. `SourceConfigLogProjection.RedactCredentials` уже редактит — не регрессировать. Receiver `user-pw=` ставится property-set (не в launch-строку) → в лог не утекает; если логируется URL — редактировать `user:pass@`.
- **Commentary contract.** Каждый новый interop-метод — XML-doc с C-сигнатурой + transfer-семантикой (как у соседей в `GstRtspServerInterop.cs`); каждая ветка матрицы auth — inline `//` с WHY + ссылкой на ADR-0071. WHY, не WHAT.

## Assumptions / closed open questions

- **OQ1 (per-server vs per-mount):** одна пара credentials на весь Source → один `GstRTSPAuth` на сервер (как TLS-cert carrier сейчас). Per-mount/per-device — вне scope. *(operator 2026-06-23)*
- **OQ2 (хранение пароля):** plaintext в `source.config.json` — паритет с `TlsConfig.Password` и `IpCameraConfig.Password` (ADR-0010 trust-operator). Redaction только в логах. *(operator 2026-06-23)*
- **OQ3 (сторонние клиенты):** VLC по `rtsp://user:pass@host:port/devices/<name>` должен играть; проверяется host-smoke вручную. *(operator 2026-06-23)*
- **Brainstorming gate:** scope чёткий, OQ закрыты → brainstorming не требуется.
- **Контракты уже готовы:** `CredentialsMode {anonymous,basic}`, `RtspCredentials {Mode,Username,Password}` (Source `SourceRtspConfig.Credentials` + Receiver `SourceLinkConfig.Credentials`), TS-зеркала в `SourceAdminClient`/`WebClient`, UI-поля (type-select + login/password) — **всё уже существует**. Contract-волна не нужна.
- **Infra уже готова (для TLS anonymous-over-TLS):** interop `RtspTokenNew`, `RtspAuthSetDefaultToken`, `RtspPermissionsNew`, `RtspPermissionsAddPermissionForRole`, `RtspMediaFactorySetPermissions`, `MiniObjectUnref`, `GTypeString`, константы `AnonymousRole`/`TokenMediaFactoryRole`/`PermMediaFactoryAccess`/`PermMediaFactoryConstruct`; `ApplyFactoryTransportAndPermissions` грантит роль на factory; `DetachAndTearDown` освобождает `_auth`. **Не дублировать — переиспользовать.**

## Scope / out of scope

**In:** Source применяет basic-auth (per-server); Receiver ingest аутентифицируется; сторонние RTSP-клиенты; снятие двух preflight-отказов (`auth_not_supported` на Source и Receiver); новый ADR-0071; doc-sync.
**Out:** RTSPS/TLS (не трогаем — basic ортогонален, но матрица «basic+TLS» поддержана попутно, см. S2); HTTP `auth.mode` остаётся `disabled`; client-cert; digest-auth; per-mount/per-device разные пары.

## File structure

- `src/RizoCast.MediaCore.Source/Rtsp/Native/GstRtspServerInterop.cs` — **Modify**: +`RtspAuthMakeBasic`, +`RtspAuthAddBasic`, +`GFree`, +`BasicAuthRole` const.
- `src/RizoCast.MediaCore.Source/Rtsp/RtspServerHost.cs` — **Modify**: удалить `EnsureAuthSupported`/вызов; вынести auth-build в helper, покрывающий матрицу {none, TLS, basic, basic+TLS}; `ApplyFactoryTransportAndPermissions` грантит роль когда TLS **или** basic; fail-fast `auth_credentials_missing`.
- `src/RizoCast.MediaCore.Source/Rtsp/AuthNotSupportedException.cs` — **Delete** (no backward-compat кода).
- `src/RizoCast.Contracts/Errors/ErrorCodes.cs` — **Modify**: +`AuthCredentialsMissing`; удалить `AuthNotSupported` (станет dead).
- `src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs` — **Modify**: `ConfigureRtspsrc` ставит `user-id`/`user-pw` когда `Credentials.Mode==Basic`.
- `src/RizoCast.Receiver/Runtime/ReceiverRuntimeOrchestrator.cs` (или где `ValidateRunnable`) — **Modify**: удалить preflight-отказ basic → `auth_not_supported` (discovery-шаг в R1).
- `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs` — **Modify**: обновить XML-doc `SourceLinkConfig.Credentials` (убрать «Phase 2 only / AuthNotSupported»).
- `docs/adr/0071-rtsp-basic-auth.md` — **Create**.
- `CLAUDE.md`, `docs/api.md`, `docs/contracts.md`, `docs/error-catalog.md`, `technical-design-document.md` — **Modify** (doc-sync, один PR).

---

## Wave W1: Source applies basic-auth

**Acceptance:** На host-smoke с `rtsp.credentials.mode="basic"` + login/password: VLC `rtsp://user:pass@127.0.0.1:8554/devices/<name>` играет; `rtsp://127.0.0.1:8554/devices/<name>` (без creds) → RTSP 401; `dotnet build` 0/0; default IT suite зелёный (anonymous-путь не регрессировал).
**Blocks:** S1 → S2 (sequential: S2 зависит от interop S1); S3 ∥ S1 (ErrorCodes независим).

### Block S1: native interop для basic-auth

- **Files:** Modify `src/RizoCast.MediaCore.Source/Rtsp/Native/GstRtspServerInterop.cs` (рядом с TLS-блоком `RtspAuthNew`/`RtspAuthSetDefaultToken`, ~190–251).
- **Inputs:** нет.
- **Engineering constraints:** native lifecycle (make_basic → `g_free`); commentary contract (C-сигнатура + transfer в XML-doc).
- **Reference:**
  - GStreamer `GstRTSPAuth` — https://gstreamer.freedesktop.org/documentation/gst-rtsp-server/rtsp-auth.html (fetched 2026-06-23).
    ```c
    GstRTSPAuth *auth = gst_rtsp_auth_new();
    GstRTSPToken *token = gst_rtsp_token_new("media.factory.role", G_TYPE_STRING, "user", NULL);
    gchar *basic = gst_rtsp_auth_make_basic("admin", "password");
    gst_rtsp_auth_add_basic(auth, basic, token);   /* auth refs token internally */
    g_free(basic);
    gst_rtsp_server_set_auth(server, auth);
    ```
    `add_basic(auth, basic, token)` регистрирует base64(user:pass)→token; токен несёт `media.factory.role` строку, по которой factory грантит доступ. `make_basic` возвращает transfer-full `gchar*` → обязателен `g_free`.
- **Implementation steps:**
  1. Добавить P/Invoke `make_basic` (возвращаем `IntPtr`, чтобы освободить через `g_free` — marshalling-as-string скопировал бы и потерял указатель на free):
     ```csharp
     /// <summary><c>gchar * gst_rtsp_auth_make_basic(const gchar* user, const gchar* pass)</c>.
     /// Builds the base64("user:pass") credential string for <see cref="RtspAuthAddBasic"/>.
     /// Transfer-full <c>gchar*</c> → caller MUST release with <see cref="GFree"/>. Returned as
     /// IntPtr (not auto-marshalled string) precisely so the original pointer survives for g_free.</summary>
     [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_auth_make_basic", CallingConvention = CallingConvention.Cdecl)]
     internal static extern IntPtr RtspAuthMakeBasic(
         [MarshalAs(UnmanagedType.LPUTF8Str)] string user,
         [MarshalAs(UnmanagedType.LPUTF8Str)] string pass);
     ```
  2. Добавить P/Invoke `add_basic`:
     ```csharp
     /// <summary><c>void gst_rtsp_auth_add_basic(GstRTSPAuth*, const gchar* basic, GstRTSPToken*)</c>.
     /// Maps the base64 credential (from <see cref="RtspAuthMakeBasic"/>) to <paramref name="token"/>.
     /// transfer-none on token — auth refs it internally; caller unrefs its own ref (MiniObjectUnref).
     /// <paramref name="basic"/> is the raw IntPtr from make_basic.</summary>
     [DllImport(GstRtspServerLib, EntryPoint = "gst_rtsp_auth_add_basic", CallingConvention = CallingConvention.Cdecl)]
     internal static extern void RtspAuthAddBasic(IntPtr auth, IntPtr basic, IntPtr token);
     ```
  3. Добавить `g_free` (если ещё нет — проверить файл; `GErrorFree` есть, но `g_free` отдельный). На `GLibLib`/`GObjectLib`-константе, используемой соседями:
     ```csharp
     /// <summary><c>void g_free(gpointer)</c>. Releases the transfer-full string from <see cref="RtspAuthMakeBasic"/>.</summary>
     [DllImport(GLibLib, EntryPoint = "g_free", CallingConvention = CallingConvention.Cdecl)]
     internal static extern void GFree(IntPtr mem);
     ```
     > Discovery: точное имя константы DLL для glib (`GLibLib`/`GLib`/`glib-2.0-0`) — взять из существующих glib-импортов в этом файле (`GSourceRemove`/`GErrorFree` секция). НЕ вводить новую константу.
  4. Добавить роль-константу рядом с `AnonymousRole`:
     ```csharp
     /// <summary>Role string carried by the basic-auth token + granted on every factory when
     /// credentials.mode=basic (ADR-0071). Distinct from <see cref="AnonymousRole"/> so the
     /// anonymous default-token path and the basic-credential path never alias.</summary>
     internal const string BasicAuthRole = "rizocast-user";
     ```
- **Verification:**
  1. `dotnet build src/RizoCast.MediaCore.Source` → 0 warnings / 0 errors.
- **Acceptance:** новые символы компилируются; XML-doc на каждом; `g_free`-константа DLL совпадает с соседним glib-импортом.
- **Risk:** неверная DLL-константа для `g_free` → `DllNotFoundException` в рантайме (не на билде). Mitigation: брать из существующего glib-импорта в том же файле, не угадывать.

### Block S2: RtspServerHost применяет basic-auth (матрица + fail-fast)

- **Files:** Modify `src/RizoCast.MediaCore.Source/Rtsp/RtspServerHost.cs` — `ExecuteAsync` (убрать вызов `EnsureAuthSupported`, ~146), удалить метод `EnsureAuthSupported` (~221–236), `BindAndAttach` auth-блок (~260–303), `ApplyFactoryTransportAndPermissions` (~1043–1069). Delete `src/RizoCast.MediaCore.Source/Rtsp/AuthNotSupportedException.cs`.
- **Inputs:** S1 (interop).
- **Engineering constraints:** native lifecycle (token + make_basic-string освобождаются после add_basic; auth refs внутренне); security (никогда не логировать pass — лог только mode+username); commentary (WHY на каждой ветке матрицы, ссылка ADR-0071); НЕ менять launch-строки factory.
- **Reference:** см. S1 (тот же официальный пример) + текущий TLS-блок `BindAndAttach` (verbatim ниже — паттерн token/default-token/unref):
    ```csharp
    // существующий TLS default-token паттерн (образец lifecycle):
    var anonToken = GstRtspServerInterop.RtspTokenNew(
        GstRtspServerInterop.TokenMediaFactoryRole, GstRtspServerInterop.GTypeString,
        GstRtspServerInterop.AnonymousRole, IntPtr.Zero);
    try { GstRtspServerInterop.RtspAuthSetDefaultToken(_auth.Raw, anonToken); }
    finally { GstRtspServerInterop.MiniObjectUnref(anonToken); }
    ```
- **Implementation steps:**
  1. В `ExecuteAsync` удалить строку `EnsureAuthSupported(cfg);` (146) и весь метод `EnsureAuthSupported` (221–236). Удалить файл `AuthNotSupportedException.cs` и поле `AuthNotSupportedEvent` (если больше не используется — проверить ссылки).
  2. Добавить fail-fast валидацию credentials в начало `BindAndAttach` (после address-set, до auth-build):
     ```csharp
     // Basic-auth requires both fields. Reaching bind with mode=basic + empty user/pass would
     // create an unsatisfiable login (every client 401s) — fail loud, not silent half-start.
     // ADR-0010 leaves save-time unvalidated; this is the runtime gate. Maps to auth_credentials_missing.
     var creds = cfg.Rtsp.Credentials;
     var basicAuth = creds.Mode == CredentialsMode.Basic;
     if (basicAuth && (string.IsNullOrEmpty(creds.Username) || string.IsNullOrEmpty(creds.Password)))
     {
         throw new InvalidOperationException(
             "auth_credentials_missing: rtsp.credentials.mode=basic requires non-empty username and password.");
     }
     ```
  3. Переписать auth-блок `BindAndAttach` (260–303) так, чтобы `_auth` создавался когда `cfg.Tls is not null` **ИЛИ** `basicAuth`. Структура:
     ```csharp
     // GstRTSPAuth is the single per-server auth object (ADR-0071 OQ1: one credential pair for all
     // mounts). It carries the TLS cert (ADR-0037, when secure-mode) AND/OR the basic-auth credential.
     // Created once here, disposed AFTER the server in DetachAndTearDown (server→auth→cert order).
     if (cfg.Tls is { } tls || basicAuth)
     {
         _auth = Native.RtspAuthSafeHandle.Create();

         if (cfg.Tls is { } tlsCfg)
         {
             // … existing cert-load + RtspAuthSetTlsAuthenticationMode(NONE) + RtspAuthSetTlsCertificate …
         }

         if (basicAuth)
         {
             // Map base64(user:pass) → a token carrying BasicAuthRole; the factory grants that role
             // access+construct (ApplyFactoryTransportAndPermissions). No default token in basic mode →
             // unauthenticated clients get RTSP 401 (that is the whole point). ADR-0071.
             var token = GstRtspServerInterop.RtspTokenNew(
                 GstRtspServerInterop.TokenMediaFactoryRole, GstRtspServerInterop.GTypeString,
                 GstRtspServerInterop.BasicAuthRole, IntPtr.Zero);
             if (token == IntPtr.Zero)
                 throw new InvalidOperationException("auth_credentials_missing: gst_rtsp_token_new returned NULL (basic token).");
             var basic = GstRtspServerInterop.RtspAuthMakeBasic(creds.Username!, creds.Password!);
             try
             {
                 GstRtspServerInterop.RtspAuthAddBasic(_auth.Raw, basic, token); // auth refs token; transfer-none
             }
             finally
             {
                 if (basic != IntPtr.Zero) GstRtspServerInterop.GFree(basic); // make_basic = transfer-full gchar*
                 GstRtspServerInterop.MiniObjectUnref(token);                  // release our token ref
             }
             // Log mode + username ONLY (never the password).
             _logger.LogInformation("rtsp-server basic-auth enabled · username={Username} (ADR-0071)", creds.Username);
         }
         else
         {
             // TLS-only (no basic): anonymous-over-TLS keeps the anon default token so unauthenticated
             // rtsps:// clients are served (ADR-0037). Existing behaviour — moved under the else.
             var anonToken = GstRtspServerInterop.RtspTokenNew(
                 GstRtspServerInterop.TokenMediaFactoryRole, GstRtspServerInterop.GTypeString,
                 GstRtspServerInterop.AnonymousRole, IntPtr.Zero);
             if (anonToken == IntPtr.Zero)
                 throw new InvalidOperationException("tls_cert_load_failed: gst_rtsp_token_new returned NULL (anonymous default token).");
             try { GstRtspServerInterop.RtspAuthSetDefaultToken(_auth.Raw, anonToken); }
             finally { GstRtspServerInterop.MiniObjectUnref(anonToken); }
         }

         GstRtspServerInterop.RtspServerSetAuth(_server.Raw, _auth.Raw);
     }
     ```
     > WHY no default-token in basic+TLS: requesting basic means anonymous is intentionally disallowed; omitting the default token makes gst-rtsp-server 401 any client without a matching basic credential, over plaintext or TLS alike.
  4. Обновить `ApplyFactoryTransportAndPermissions` (1043) — грантить роль когда TLS **или** basic; грантовать `BasicAuthRole` в basic-режиме, `AnonymousRole` в TLS-anon-режиме:
     ```csharp
     private static void ApplyFactoryTransportAndPermissions(SourceConfig cfg, RtspMediaFactorySafeHandle factory)
     {
         var transports = GstRtspServerInterop.GstRtspLowerTrans.Tcp;
         if (cfg.Tls is not null) transports |= GstRtspServerInterop.GstRtspLowerTrans.Tls;
         factory.SetProtocols(transports);

         var basicAuth = cfg.Rtsp.Credentials.Mode == CredentialsMode.Basic;
         // Permission checks turn on as soon as ANY auth object is set on the server. Without an explicit
         // role grant a factory denies everyone. Grant the role that the active credential path carries:
         // BasicAuthRole when basic, else AnonymousRole (TLS anonymous-over-TLS). No auth → no perms (plaintext
         // anonymous, byte-identical to pre-Phase-7). ADR-0071 / ADR-0037.
         if (cfg.Tls is null && !basicAuth) return;

         var role = basicAuth ? GstRtspServerInterop.BasicAuthRole : GstRtspServerInterop.AnonymousRole;
         var perms = GstRtspServerInterop.RtspPermissionsNew();
         if (perms == IntPtr.Zero)
             throw new InvalidOperationException("rtsp_server_start_failed: gst_rtsp_permissions_new returned NULL.");
         try
         {
             GstRtspServerInterop.RtspPermissionsAddPermissionForRole(
                 perms, role, GstRtspServerInterop.PermMediaFactoryAccess, GstRtspServerInterop.GTrue);
             GstRtspServerInterop.RtspPermissionsAddPermissionForRole(
                 perms, role, GstRtspServerInterop.PermMediaFactoryConstruct, GstRtspServerInterop.GTrue);
             GstRtspServerInterop.RtspMediaFactorySetPermissions(factory.Raw, perms);
         }
         finally { GstRtspServerInterop.MiniObjectUnref(perms); }
     }
     ```
  5. Обновить XML-doc `RtspAuthSafeHandle` (`RtspSafeHandles.cs:204`): убрать «ONLY as a TLS-cert carrier» — теперь несёт TLS cert и/или basic credential (ADR-0071). `DetachAndTearDown` уже освобождает `_auth` — менять не нужно.
- **Verification:**
  1. `dotnet build` → 0/0.
  2. `pwsh tests/run-source-tests.ps1 -Suite default` → зелёный (anonymous-путь без auth-объекта не регрессировал — RTSP-wire кейсы коннектятся без creds).
  3. host-smoke: запустить `Source.Host.exe` с `credentials.mode="basic"`+login/password; VLC `rtsp://user:pass@127.0.0.1:8554/devices/<name>` играет; без creds → 401; `0 faults` в JSON-Lines; лог содержит `username=` но НЕ пароль.
- **Acceptance:** матрица проходит: anonymous (no auth obj) ✓, basic (401 без creds, играет с creds) ✓.
- **Risk:** factory permission attach должен случиться ДО mount/attach — `ApplyFactoryTransportAndPermissions` уже вызывается в `MountDeviceFactory`/`TryMountPassthrough` до `ReleaseToMountPoints`; убедиться, что новая ветка не сдвинула порядок. Mitigation: не трогать call-sites, только тело метода.

### Block S3: error-catalog + ErrorCodes (auth_credentials_missing; убрать auth_not_supported)

- **Files:** Modify `src/RizoCast.Contracts/Errors/ErrorCodes.cs`; Modify `docs/error-catalog.md`. (∥ с S1.)
- **Inputs:** нет.
- **Engineering constraints:** commentary contract.
- **Reference:** существующий `ErrorCodes` стиль (37 callers) — следовать соседним const-полям (`RtspServerStartFailed` и т.п.).
- **Implementation steps:**
  1. В `ErrorCodes.cs` добавить:
     ```csharp
     /// <summary>rtsp.credentials.mode=basic but username and/or password is empty (ADR-0071).
     /// Runtime fail-fast at RTSP bind — ADR-0010 leaves save-time unvalidated.</summary>
     public const string AuthCredentialsMissing = "auth_credentials_missing";
     ```
  2. Удалить `AuthNotSupported` const (basic теперь supported → код мёртв; no backward-compat). Discovery: `Grep "AuthNotSupported"` по solution — все ссылки снимаются в S2 (Source throw) + R1 (Receiver preflight) + ReceiverConfig.cs doc; убедиться, что после них поле без референсов, затем удалить.
  3. В `docs/error-catalog.md`: добавить строку `auth_credentials_missing` (HTTP/RTSP context, описание); удалить строку `auth_not_supported`.
- **Verification:**
  1. `dotnet build` → 0/0 (после S2/R1, иначе dangling refs — отметить как зависимость порядка: S3-удаление `AuthNotSupported` мержить после S2+R1).
- **Acceptance:** `Grep "AuthNotSupported"` = 0 совпадений; `auth_credentials_missing` есть в коде и каталоге.
- **Risk:** удаление const до снятия ссылок ломает билд. Mitigation: добавление `AuthCredentialsMissing` независимо (можно сразу); удаление `AuthNotSupported` — последним, после S2+R1.

---

## Wave W2: Receiver ingest + docs

**Acceptance:** Receiver ingest+recording против basic-auth Source: device list → connect → playback без desync/артефактов → recording финализируется (паритет с anonymous, см. memory `receiver-cannot-ingest-device-mounts`); все docs синхронны; ADR-0071 Accepted-pending-gate. `dotnet build` + `npm run build` 0/0.
**Blocks:** R1 ∥ R2 (код и docs независимы; R2 только не мержить раньше, чем поведение подтверждено).

### Block R1: Receiver прокидывает credentials в rtspsrc

- **Files:** Modify `src/RizoCast.MediaCore.Receiver/Ingest/RtspIngestPipeline.cs` — `ConfigureRtspsrc` (321–357); Modify Receiver preflight (discovery: `ReceiverRuntimeOrchestrator.ValidateRunnable` или соседний — `Grep "AuthNotSupported"` в `src/RizoCast.Receiver`/`MediaCore.Receiver`); Modify `src/RizoCast.Contracts/Receiver/ReceiverConfig.cs` doc (87).
- **Inputs:** нет (независим от W1 для билда; для host-smoke нужен W1).
- **Engineering constraints:** security (`user-pw` через property-set, НЕ в URL/launch-лог); commentary (WHY + ADR-0071); React N/A.
- **Reference:** текущий `ConfigureRtspsrc` (verbatim, 354–356 — явный no-op, который меняем):
    ```csharp
    // Auth anonymous-only (auth.mode="disabled", matches Source). user-id/user-pw default
    // is null, so any setting would itself be a deviation — no call, defaults stand.
    ```
    Образец property-set creds — `IpCameraPassthroughLaunchBuilder` (но там launch-строка; здесь `Element.Prop`).
- **Implementation steps:**
  1. Заменить no-op (354–356) на:
     ```csharp
     // Basic-auth (ADR-0071): forward operator credentials to the same WWW-Authenticate handshake the
     // Source now requires. Set via element properties (NOT embedded in the location URL) so the password
     // never appears in any pipeline/launch log. Anonymous mode leaves user-id/user-pw at their null
     // default → unauthenticated DESCRIBE, byte-identical to pre-ADR-0071.
     var creds = cfg.Source.Credentials;
     if (creds.Mode == CredentialsMode.Basic)
     {
         rtspsrc.Prop("user-id", creds.Username ?? string.Empty);
         rtspsrc.Prop("user-pw", creds.Password ?? string.Empty);
     }
     ```
  2. Discovery + удалить Receiver preflight, который кидает `auth_not_supported` на basic (упомянут в `SourceLinkConfig.Credentials` doc и `MediaFactsDetector`-соседях). `Grep "AuthNotSupported"` в Receiver-проектах; снять ветку.
  3. Обновить XML-doc `SourceLinkConfig.Credentials` (`ReceiverConfig.cs:87`): убрать «Phase 2 only exercises Anonymous; Basic surfaces AuthNotSupported»; заменить на «Basic forwards user-id/user-pw to rtspsrc (ADR-0071)».
- **Verification:**
  1. `dotnet build` → 0/0.
  2. host-smoke (после W1): Receiver `POST /api/runtime/start` против basic-auth Source → ingest коннектится, recording финализируется; в Receiver-логах нет пароля.
- **Acceptance:** Receiver играет basic-auth mount; anonymous mount по-прежнему работает; `Grep "AuthNotSupported"` в Receiver = 0.
- **Risk:** rtspsrc принимает creds либо через props, либо через URL — props надёжнее и не светят лог. Mitigation: props-путь (выбран); если негатив на host-smoke — fallback embed в `BuildRtspUrl` (alternatives: URL-embed `user:pass@`, но тогда обязательна redaction в логе location).

### Block R2: ADR-0071 + doc-sync

- **Files:** Create `docs/adr/0071-rtsp-basic-auth.md`; Modify `CLAUDE.md`, `docs/api.md`, `docs/contracts.md`, `docs/error-catalog.md` (если не закрыто S3), `technical-design-document.md`, `docs/adr/README.md` (index).
- **Inputs:** S2/R1 (фиксируем фактическое поведение).
- **Engineering constraints:** doc-maintenance protocol (ADR append-only; старые ADR не редактируем — только Status); commentary contract.
- **Reference:** соседние ADR (0037 TLS, 0055 secure-mode) — формат Context/Decision/Consequences/Status.
- **Implementation steps:**
  1. `docs/adr/0071-rtsp-basic-auth.md` — Status `Accepted` (pending gate). Зафиксировать: OQ1 per-server одна пара; OQ2 plaintext в config (паритет 0037/0039, ADR-0010); один `GstRTSPAuth` несёт cert+basic; матрица {none,TLS,basic,basic+TLS}; нет default-token в basic → 401; `BasicAuthRole`; `auth_credentials_missing`; снятие `auth_not_supported`. Связь с 0037 (TLS ортогонален, не superseded).
  2. CLAUDE.md §Архитектурные инварианты — пункт «TLS operator-provisioned + auth still disabled»: уточнить, что RTSP basic-auth теперь доступен (per-server, ADR-0071); HTTP `auth.mode` остаётся `disabled`; убрать формулировку «basic still rejected by EnsureAuthSupported».
  3. `docs/api.md` / `docs/contracts.md`: `credentials` функционален (убрать «Phase 1b unsupported / anonymous only»).
  4. `docs/error-catalog.md`: `auth_credentials_missing` добавлен, `auth_not_supported` удалён (если не сделано в S3).
  5. `technical-design-document.md` §API & Contracts / RTSP: отразить basic-auth + матрицу.
  6. `docs/adr/README.md`: добавить 0071 в индекс.
- **Verification:**
  1. Ручная вычитка: `Grep "anonymous"`/`"auth_not_supported"`/`"EnsureAuthSupported"` по docs — нет осиротевших упоминаний «basic не поддержан».
- **Acceptance:** ADR-0071 создан + проиндексирован; CLAUDE.md/TDD/api/contracts/error-catalog синхронны с кодом.
- **Risk:** рассинхрон docs ↔ код. Mitigation: R2 мержится в том же PR, что W1+R1.

---

## Self-review

- **Spec coverage:** Source-apply (S1+S2), Receiver-ingest (R1), interop (S1), удаление preflight ×2 (S2 Source + R1 Receiver), error-catalog (S3), redaction (charter + S2/R1 — уже существует, не регрессировать), ADR+docs (R2), сторонние клиенты VLC (S2 acceptance). Контракты/UI — уже существуют (Assumptions). Покрыто.
- **Placeholder scan:** один намеренный discovery-шаг (DLL-константа `g_free` в S1; Receiver preflight location в R1; точные ссылки `AuthNotSupported` в S3) — это «найди существующий сосед/референс», не «реши потом»; каждый с конкретной командой (`Grep`) и fallback. Прочее — полные code-блоки.
- **Type consistency:** `BasicAuthRole` вводится в S1, используется в S2 (token) + S2 (ApplyFactory grant) — один источник. `AuthCredentialsMissing` вводится S3, кидается S2 (строкой `auth_credentials_missing` — маппинг exception→код в API boundary существующим ladder'ом; проверить, что boundary мапит InvalidOperationException с этим текстом, либо ввести типизированный exception — отметить в S2 как под-решение).
- **Charter coverage:** S1/S2 — native lifecycle + security; R1 — security (props не URL); R2 — doc protocol. Покрыто.

> **Открытый под-вопрос для имплементации (не блокирует план):** маппинг `auth_credentials_missing` на API boundary — нужен ли типизированный exception (как `AuthNotSupportedException` был) или достаточно строкового кода в сообщении? Решить в S2 по тому, как boundary-ladder в `RtspServerHost`/host мапит текущие `InvalidOperationException` (`tls_cert_load_failed`, `rtsp_server_start_failed` — они строковые в message). Следовать существующему паттерну.
