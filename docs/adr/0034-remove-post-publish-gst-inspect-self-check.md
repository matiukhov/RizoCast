# 0034. Remove the post-publish `gst-inspect` self-check from the publish scripts

- Date: 2026-05-28
- Status: Accepted
- Supersedes (in part): [ADR-0013](0013-portable-distribution-windows-x64.md) §Decision item 5 ("Fail-fast verification") + §Self-check tiers. The curated-whitelist + per-file copy fail-fast from ADR-0013 remain in force.

## Context

[ADR-0013](0013-portable-distribution-windows-x64.md) introduced the portable Win x64 distribution via an explicit curated whitelist + a **post-copy `gst-inspect-1.0` self-check** as a safety net: after copying the DLLs, the script ran `gst-inspect-1.0 <element>` over the list of MUST-tier plugins (`$MustPlugins`) with pinned PATH/`GST_PLUGIN_PATH_1_0`, and `throw`'d if any element failed to load. Later a second self-check block was added — a managed-bindings smoke via `Host.exe --check-runtime` (`Gst.Application.Init()` under an isolated PATH).

In practice (operator feedback 2026-05-28) both checks proved to be of little value:

1. **They waste time.** The `gst-inspect` self-check spawns a separate process for each of the ~30–40 MUST/SHOULD elements — tens of seconds per publish, and on every iteration of the dev cycle at that.
2. **They give false-green on real missing-DLL cases.** Both checks cover only what loads at *initialization*: `gst-inspect <element>` registers the plugin, and `--check-runtime` only gets as far as `Gst.Application.Init()`. Plugins that GStreamer loads **lazily** at the first build of the media plane (for example `cmafmux`/`appsink` load only when `DashBranch` builds its chain; encoders — at `runtime/start`) are **never touched** by the self-check. A missing transitive DLL of such a plugin passes the self-check green and only fails at the operator's runtime. So the check creates a false sense of coverage while not closing exactly the class of error it was introduced for.

The real validation of the bundle is **running the application** against it (the Phase 2 manual gate step): it traverses every branch of the media plane and surfaces any missing DLL where it is actually used. That validation already exists in the gate procedure.

## Decision

1. **Remove both self-check blocks** from `build/publish-source.ps1` and `build/publish-receiver.ps1`: both the `gst-inspect` MUST/SHOULD loop and the managed-bindings `--check-runtime` smoke. Along with them, the now-dead `$MustPlugins` / `$ShouldPlugins` arrays (lists of **element names**, used only in the self-check) and the `-SkipSelfCheck` parameter are removed.

2. **The copy mechanics and their own fail-fast are NOT touched.** The lists of **DLL names** (`$RuntimeBinFiles` / `$SupportLibFiles` / `$PluginLibFiles` / `$PluginFiles`) and the `Copy-WhitelistFiles` function stay as they are. `Copy-WhitelistFiles` keeps its `throw "Whitelist entries not found …"` if a whitelisted DLL is absent from the source GStreamer installation — so "forgot to add a file to the whitelist" / "file dropped out of upstream" is still caught fail-fast at publish time. Only the "does the plugin load" check is removed, not the "was the file copied" check.

3. **`gst-inspect-1.0.exe` stays in the bundle** — as an operator-diagnostic tool on the target machine ("which plugins loaded?"), not as part of publish validation.

4. **Bundle validation moves to running the application** (the manual gate step). This is the only check that traverses the lazily-loaded media plane.

## Consequences

- **What it gives.** Faster publish (no tens of `gst-inspect` spawns). No false sense of coverage: the check that turned green for a genuinely broken bundle disappears. Less code in the scripts (element-name lists + two self-check blocks + `-SkipSelfCheck`).
- **What it costs.** No automatic bundle check at publish time. A missing transitive DLL will surface on the first run of the application against the bundle (the gate step), not at the end of the publish script. Given that the self-check did not catch this class for lazily-loaded plugins anyway, the net loss of coverage is small.
- **Invariant preserved.** "Whitelisted but absent-from-source DLL → publish fail" remains (via `Copy-WhitelistFiles`). The bundle still does not depend on the operator's PATH at runtime (all needed DLLs are copied per the whitelist).
- **Historical ADRs.** Mentions of `$MustPlugins` / MUST-tier self-check in [ADR-0009](0009-audio-layout-enum-with-cyclic-fill.md), [ADR-0014](0014-gstreamer-1-24-lts-pin-rav1e-sw-av1.md), [ADR-0015](0015-branch-gating-via-inter-elements.md), [ADR-0022](0022-gstreamer-sharp-in-repo-fork.md), [ADR-0025](0025-cmafmux-with-managed-mpd-writer.md) become historical (append-only, not edited). Whitelisting of the corresponding DLLs in `$PluginFiles` remains in force — only the validation changed, not the copy.
- **Docs sync (same PR).** CLAUDE.md §Build/publish, `phase-2.md` gate item #3, `phase-2-plan.md` W2.6 acceptance + Block F1 — the "self-check passes" assertion is removed. ADR-0013 Status gets a note about the partial supersede.

## References

- `build/publish-source.ps1`, `build/publish-receiver.ps1` — removed self-check blocks + `$MustPlugins`/`$ShouldPlugins`/`-SkipSelfCheck`; retained `Copy-WhitelistFiles` + whitelist arrays.
- [ADR-0013](0013-portable-distribution-windows-x64.md) §Decision item 5 + §Self-check tiers — superseded in part.
- master-tracker.md Phase 2 blockers/decisions log (2026-05-28) — operator feedback that prompted the change.
