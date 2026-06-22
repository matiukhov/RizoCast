# Contributing to RizoCast

Thanks for your interest in contributing! This document explains how to get set
up and what we expect from contributions.

## Code of Conduct

This project adheres to a [Code of Conduct](CODE_OF_CONDUCT.md). By
participating, you are expected to uphold it.

## Getting started

1. **Requirements:** Windows x64, the .NET 10 SDK, Node.js (for the React
   front-ends), and a working GStreamer 1.29+ development environment. See
   `build/check-prereqs.cmd` and `build/dev.cmd`.
2. **Build:** `pwsh build/publish-source.ps1` and
   `pwsh build/publish-receiver.ps1` produce portable bundles. For day-to-day
   development the hosts fall back to an operator-provisioned GStreamer when no
   bundled `runtime/` is present.
3. **Test:** `pwsh tests/run-source-tests.ps1 -Suite default` runs the
   black-box Source integration suite. See [tests/README.md](tests/README.md).

## How we work

- **Read the docs first.** [`technical-design-document.md`](technical-design-document.md)
  is authoritative for architecture; the `docs/adr/` directory records *why*
  decisions were made. The navigation table in
  [`CLAUDE.md`](CLAUDE.md) maps questions to the right document.
- **Architecture decisions are append-only.** Changing a decision means a new
  ADR plus a status update on the old one — never editing the original.
- **Documentation is a contract.** If you change an invariant, DTO, or API
  endpoint, update the corresponding docs in the same change. Code and docs
  drifting out of sync is treated as a bug.
- **Comment the *why*.** Public/internal types and methods carry XML-doc;
  non-trivial guards and magic numbers carry inline comments explaining the
  reason, not the mechanics. See [`docs/code-commentary.md`](docs/code-commentary.md).
- **No backward-compatibility cruft.** This is a green-field project; there is
  no "old version". Avoid legacy aliases, migrations, and compatibility shims.

## Pull requests

1. Keep changes focused and accompanied by any required doc updates.
2. Make sure the solution builds cleanly and relevant tests pass.
3. Write clear commit messages explaining *why* a change is made.
4. Open a PR against `main` and fill out the PR template.

By contributing, you agree that your contributions will be licensed under the
[Apache License 2.0](LICENSE).
