# 0008. Library-first: thin Host projects, endpoint mapping extension method

- Date: 2026-05-13
- Status: Accepted

## Context

Source.Host and Receiver.Host must work identically in console and Windows Service mode (via the `UseWindowsService()` toggle). If domain logic lives in the Host, any change of hosting context requires testing two code paths.

Options:
1. Logic directly in the Host project — simpler at the start, but mixes bootstrap with domain.
2. Library-first — thin Host, domain in `RizoCast.Source` / `RizoCast.Receiver`, endpoints mapped via an extension method.

## Decision

Host projects contain only:
- Parsing of `--config`, `--data-dir`.
- `Host.CreateApplicationBuilder()`, `UseWindowsService()`.
- Registration of services from the domain library.
- `app.MapSourceApi()` / `app.MapReceiverApi()` extension method from the library.
- `app.Run()`.

No endpoint logic, validation, or media code in the Host.

## Consequences

- `UseWindowsService()` without changes in the libraries — the SCM context determines behaviour.
- Endpoints, validators, runtime state — all unit-testable without bootstrap.
- The domain library is the sole strategy for adding a new endpoint.
- The Host project changes only when bootstrap or CLI args change.
- The solution layout (see [solution-layout.md](../solution-layout.md)) explicitly separates Host vs Library.

See TDD §Component Deep Dive Source.Host / Receiver.Host, §Contextual Instructions.
