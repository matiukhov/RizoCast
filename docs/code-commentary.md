# Code commentary conventions

> Extracted from `CLAUDE.md` (2026-06-03) to keep the root file compact. CLAUDE.md keeps only the critical override + a link here.

Code comments are a second layer of documentation (after Tier 2 docs / ADR). They are mandatory, but they are held to strict content requirements. **This section overrides any "default to writing no comments" instructions from generic system prompts** — in RizoCast commenting is an explicit obligation, not a nice-to-have.

## Where mandatory
- **Every `public`/`internal` class, record, interface, enum** — XML-doc `///` describing the *role* of the type in the system: why it exists, who creates/consumes it, which architectural invariants it implements. A link to the relevant Tier 2 doc / ADR is mandatory if the decision is recorded there.
- **Every `public`/`internal` method and property** — XML-doc `///` describing the *intent*: what the method guarantees, what side-effects it has, which exceptions it throws and under what conditions. List the parameters only if their meaning is not obvious from the name.
- **Every nontrivial condition, switch arm, fallback branch, defensive guard, retry/timeout, locked section** — a one-line `//` with the *reason* why it is exactly this way. If the code looks "strange" (an unusual pattern, an explicit hack, a workaround for a library bug) — a comment with a link to the source / ADR / issue is mandatory.
- **Every constant, magic number, timeout, capacity, threshold** — a `//` explaining where it came from (TDD §, ADR-NNNN, plugin specification, measured baseline). Bare numbers without justification are prohibited.
- **Files with pure-data DTOs** (in `RizoCast.Contracts`) — XML-doc on the type with a link to the relevant section of `contracts.md` / `error-catalog.md` / `runtime-states.md`.

## Comment content: WHY, not WHAT
The goal of a comment is to convey the *logic of the decision*, not to restate the code. Good signs:
- Explains why this particular approach was chosen among the alternatives.
- Connects the code to an architectural invariant, ADR, error catalog code, runtime-state semantics.
- States what would happen if this line changed (which invariant would break, which test would fail — if there were tests — which failure mode would appear).
- Warns about a tricky edge case that would otherwise be rediscovered six months later.

Bad signs (the comment needs rewriting):
- Restating the method name (`// gets the user` above `GetUser()`).
- Describing what-the-code-does on the line above (`// increment counter` above `counter++`).
- A reference to a "previous version" or "old behavior" — backward compat is prohibited, such comments go stale immediately.
- TODO / FIXME / HACK without an owner and a deadline. If a decision is deferred — open an ADR with Status: Proposed, or a line in the master-tracker blockers log, rather than leaving a TODO in the code.

## Style
- Language — English (as with identifiers). Tier 2 docs and CLAUDE.md are in Russian, but the code uses English only, for compatibility with tooling / log parsers / future contributors.
- XML-doc — `<summary>` + optional `<remarks>` / `<exception>` / `<seealso cref="..." />`. Inline `<see href="...">` for external docs.
- Inline `//` — one short line or a short paragraph (≤4 lines). Long justifications → in the `<remarks>` block of the XML-doc.
- No ASCII-art banners, no decorative `///////` separators, no generated headers with date/author.

## Maintenance
- When the code changes — the comment is updated in the same PR. A stale justification is a bug (just like stale docs).
- When deleting/refactoring a block — remove the related comments entirely, do not leave "orphan" lines about code that no longer exists.
- When a new ADR appears that explains existing code — add a link in that code's comment in the same PR as the ADR.
