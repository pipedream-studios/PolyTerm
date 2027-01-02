# Security

## Reporting a problem

**Please don't open a public issue or pull request for a security problem.** Report it privately instead:
[Report a vulnerability](https://github.com/pipedream-studios/PolyTerm/security/advisories/new), also on the
repository's **Security** tab. You need a GitHub account. The report and any discussion on it stay private unless an
advisory is published.

Please include, as far as you can:

- what someone could do with it, and what they would need first (such as a malicious server, or an account on the
  same computer)
- the steps to reproduce it
- your PolyTerm version, how you installed it, and your operating system
- the protocol or feature involved, and the server's software if it matters

Leave out real passwords, keys and host names. PolyTerm's logs can contain some of these, so
[check a log](README.md#troubleshooting-logs) before attaching it.

## Which versions get fixes

Fixes go into a new release. So far, no older version has had a fix of its own, so please update to the
[latest release](https://github.com/pipedream-studios/PolyTerm/releases/latest). [Updates](README.md#updates)
explains how PolyTerm updates itself.

## Bundled libraries

A [daily check](.github/workflows/vcpkg-advisories.yml) looks for published security advisories for FreeRDP, OpenSSL
and the other C libraries that the Windows and macOS builds take from vcpkg, plus the `libjpeg-turbo` that the Linux
build bundles. On Linux, PolyTerm uses your distribution's FreeRDP, so its fixes come from your distribution.

## Checking a download

PolyTerm checks the project's signature before it installs an update. To check a file you downloaded yourself, from
version 1.5.0 on, use its GitHub attestation: the command is under **Attestations** in
[The signing key](docs/releasing.md#the-signing-key).
