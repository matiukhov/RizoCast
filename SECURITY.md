# Security Policy

## Security posture

RizoCast is designed to run on a **trusted local machine or LAN**. Please be
aware of the following before deploying it:

- **No authentication.** Authentication is currently a placeholder
  (`auth.mode = "disabled"`). Anyone who can reach the Source API (`:5444`),
  the Receiver API/WebClient (`:5080`), or the RTSP server can view streams and
  change configuration. Do **not** expose these ports to the public internet.
- **TLS is optional and operator-provisioned.** HTTPS/WSS/RTSPS can be enabled
  per host, using an operator-supplied certificate or an app-generated
  self-signed certificate. TLS provides transport encryption only — it is
  **not** a substitute for authentication (connections are anonymous-over-TLS).
- **Trust-the-operator configuration.** Config values are not schema-validated;
  invalid values fail loudly at runtime rather than being rejected up front.

Run RizoCast behind a firewall, on an isolated network segment, or via a VPN.
Do not bind it to a public interface.

## Supported versions

This project is in active development and has not yet reached a stable release.
Security fixes are applied to the `main` branch.

## Reporting a vulnerability

If you discover a security vulnerability, please report it **privately** rather
than opening a public issue:

1. Use GitHub's [private vulnerability reporting](https://docs.github.com/en/code-security/security-advisories/guidance-on-reporting-and-writing-information-about-vulnerabilities/privately-reporting-a-security-vulnerability)
   ("Report a vulnerability" under the repository's **Security** tab), or
2. Contact the maintainer directly.

Please include a description of the issue, steps to reproduce, and the potential
impact. We will acknowledge your report and work with you on a fix and
coordinated disclosure. Please give us a reasonable amount of time to address
the issue before any public disclosure.
