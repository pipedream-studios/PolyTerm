# AUR package (`polyterm-bin`)

`PKGBUILD` here packages the official Linux portable release tarball (`PolyTerm-<version>-linux-x64.tar.gz`)
for Arch Linux and derivatives (including CachyOS), installing the app into `/opt/polyterm`, symlinking
`polyterm`, `polyterm-gui`, and `polyterm-mcp` into `/usr/bin`, and installing the `.desktop` entry,
hicolor PNG icons, and third-party licence notices under `/usr/share`.

**Not submittable until the next release after `v1.3.0`.** The `v1.3.0` tarball predates issue #197 and
does not contain `share/applications/polyterm.desktop` or `share/icons/hicolor/`. `pkgver` and
`sha256sums` in `PKGBUILD` are intentional placeholders so nobody submits it by accident before a
tarball with those assets is published.

## Updating and submitting to the AUR

1. Tag and publish the next release (`v1.4.0` or whatever version is next) so
   `.github/workflows/release.yml` attaches `PolyTerm-<version>-linux-x64.tar.gz` to the GitHub Release.
2. On an Arch-based machine, set `pkgver` in `PKGBUILD` to the released version (and reset `pkgrel=1`).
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

- **RDP (`freerdp`):** The release tarball's `libpolyterm_rdp_shim.so` is compiled on Ubuntu against
  system FreeRDP 3 (`libfreerdp-client3` and `libwinpr3`). On Arch/CachyOS, install `freerdp` for RDP
  support and verify it connects after updating; if FreeRDP's soname ever diverges from the release
  runner's, RDP degrades to unavailable while every other protocol continues to work.
- **No `.install` scriptlet:** Arch's `pacman` hooks refresh the desktop entry database and hicolor
  icon cache automatically when files are installed under `/usr/share/applications` and
  `/usr/share/icons/hicolor`.
