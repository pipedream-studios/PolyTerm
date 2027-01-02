# AUR package (`polyterm-bin`)

`PKGBUILD` here packages the official Linux portable release tarball (`PolyTerm-<version>-linux-x64.tar.gz`)
for Arch Linux and derivatives (including CachyOS), installing the app into `/opt/polyterm`, symlinking
`polyterm`, `polyterm-gui`, and `polyterm-mcp` into `/usr/bin`, and installing the `.desktop` entry,
hicolor PNG icons, and third-party licence notices under `/usr/share`.

**Not published to the AUR yet** (decided 2026-12-21), so no release needs this today. It is kept ready
for when that changes; after that, do it after every release (see
[`docs/releasing.md`](../../../docs/releasing.md)). The package installs the published tarball, so it
can only be updated once that release exists. `v1.3.0` and earlier can't be packaged: those tarballs
predate issue #197 and lack `share/applications/polyterm.desktop` and `share/icons/hicolor/`, so
`v1.4.0` is the first version that can be submitted.

`sha256sums` in `PKGBUILD` is an intentional placeholder, so nobody submits the repo copy by accident.
The real hash goes into the copy you push to the AUR, not back into this repo.

## Updating and submitting to the AUR

1. Tag the release so `.github/workflows/release.yml` builds and attaches
   `PolyTerm-<version>-linux-x64.tar.gz` to the draft GitHub Release, then sign and publish it.
2. On an Arch-based machine, check `pkgver` in `PKGBUILD` is the released version (the release's
   version-bump pull request sets it) and `pkgrel=1`.
3. Update `sha256sums` against the published GitHub Release tarball (not a local build):
   ```bash
   updpkgsums
   ```
   (from `pacman-contrib`, or download the tarball and run `sha256sum PolyTerm-<version>-linux-x64.tar.gz`).
4. Build, lint, and test locally:
   ```bash
   makepkg -si
   namcap PKGBUILD polyterm-bin-*.pkg.tar.*
   ```
   Check that `polyterm --version`, `polyterm-gui` (including its launcher and taskbar icon), and
   `polyterm-mcp` work as expected.
5. Generate `.SRCINFO` (required by the AUR):
   ```bash
   makepkg --printsrcinfo > .SRCINFO
   ```
6. Push `PKGBUILD` and `.SRCINFO` to the AUR git repo (`ssh://aur@aur.archlinux.org/polyterm-bin.git`).

## Notes

- **Updates:** the package puts a `package-managed` file beside the binary, so PolyTerm leaves updating to the
  package manager. See [`docs/packaging.md`](../../../docs/packaging.md).
- **RDP (`freerdp`):** The release tarball's `libpolyterm_rdp_shim.so` is compiled on Ubuntu against
  system FreeRDP 3 (`libfreerdp-client3` and `libwinpr3`). On Arch/CachyOS, install `freerdp` for RDP
  support and verify it connects after updating; if FreeRDP's soname ever diverges from the release
  runner's, RDP degrades to unavailable while every other protocol continues to work.
- **No `.install` scriptlet:** Arch's `pacman` hooks refresh the desktop entry database and hicolor
  icon cache automatically when files are installed under `/usr/share/applications` and
  `/usr/share/icons/hicolor`.
