# Winget manifest

Three files here follow the [winget-pkgs manifest schema](https://github.com/microsoft/winget-pkgs/tree/master/doc/manifest/schema/1.6.0)
for submitting PolyTerm to the community [`microsoft/winget-pkgs`](https://github.com/microsoft/winget-pkgs)
repo, so `winget install PipedreamStudios.PolyTerm` works for anyone:

- `PipedreamStudios.PolyTerm.yaml` — version manifest
- `PipedreamStudios.PolyTerm.installer.yaml` — installer manifest (points at the win-x64 MSI)
- `PipedreamStudios.PolyTerm.locale.en-US.yaml` — default locale manifest (description, license, tags)

**Not submitted to `microsoft/winget-pkgs` yet.** The three manifest files here are kept as
templates with placeholder version (`0.9.0`) and hash (`InstallerSha256`) values so nobody submits
them by accident. Note also that the installer manifest still has `Scope: machine`, whereas
`packaging/windows/msi/PolyTerm.wxs` is now dual-scope (`perMachineOrUser` — per-user via
`MSIINSTALLPERUSER=1` or per-machine, issue #705) and should be updated before submitting.

## To actually finish and submit this

1. Cut a release following [`docs/releasing.md`](../../../docs/releasing.md): pushing the tag runs
   `.github/workflows/release.yml`, which builds, smoke-tests, and attaches
   `PolyTerm-<version>-win-x64.msi` to a **draft** GitHub Release; approve signing and publish the
   release so the MSI has a permanent public URL.
2. Compute the real installer hash from the published asset:
   ```powershell
   Get-FileHash "PolyTerm-<version>-win-x64.msi" -Algorithm SHA256
   ```
   (or download it fresh and hash that — don't hash a local build, the release artifact's bytes are
   what winget actually validates against.)
3. Update all three files here: `PackageVersion` (all three), `InstallerUrl`/`InstallerSha256`,
   and the installer `Scope` entries to match the dual-scope MSI.
4. Validate locally before submitting — either the
   [`winget-create`](https://github.com/microsoft/winget-create) tool
   (`wingetcreate update PipedreamStudios.PolyTerm --version <version> --urls <msi-url> --submit`, which
   handles the hash computation and PR automatically), or `winget validate --manifest .` if you have
   the manifest files staged in winget-pkgs' own expected directory layout
   (`manifests/p/PipedreamStudios/PolyTerm/<version>/`).
5. Submit as a PR to `microsoft/winget-pkgs` (or let `wingetcreate --submit` do it, which needs a
   GitHub token with permission to fork/PR that repo).

## If a win-arm64 release is ever published too

`packaging/windows/build-msi.ps1`/`build-portable-zip.ps1` already support
`-RuntimeIdentifier win-arm64` (see issue #18), but `release.yml` doesn't invoke them with it yet —
that's a separate, deliberate change to the actual release pipeline's output, not bundled into this.
If/when it is, add a second entry under `Installers:` in the installer manifest with
`Architecture: arm64` and its own `InstallerUrl`/`InstallerSha256`, matching the `x64` entry's shape.
