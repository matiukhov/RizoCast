# 0005. Greenfield: no backward-compatibility code

- Date: 2026-05-13
- Status: Accepted

## Context

The project is at the greenfield stage — no code, no versions, no users. The temptation to "defend" against future breaking changes leads to: v1/v2 schema aliases, double-writes, deprecated markers, conditional fallback parsers, migration scripts from non-existent formats.

Each such defense is:
- Extra code with nothing to maintain it against.
- Hidden state divergence: the old form is "sometimes" processed.
- A constant temptation to keep the old field "just in case."

## Decision

No backward-compatibility code until the first GA release.
- There is always one contract — the current one.
- A DTO changes → the old field is removed in the same PR.
- A schema changes → old configs are invalid, fail fast.
- `[Obsolete]`, v1-aliases, double-writes, migration code — prohibited.

## Consequences

- A contract change = full redeploy + regeneration of all `*.config.json`. This is acceptable in the greenfield phase.
- The ADR captures "why the contract became this way"; old code does not remain as a comment.
- `hardware-map.json` — a single current schema **without `schemaVersion`**; on a structural mismatch (malformed JSON, unknown enum, missing field) the file is deleted and a `startup-full` runs (see [hardware-detection.md](../hardware-detection.md)).
- After the first GA release this ADR will be superseded by an ADR that defines the real compatibility window. Until then — strict.

See CLAUDE.md §Architectural invariants, TDD §Contextual Instructions for AI Generator.
