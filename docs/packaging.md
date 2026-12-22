# Packaging PolyTerm

For anyone who packages PolyTerm for a package manager.

## Leave updates to the package manager

PolyTerm can check GitHub for a newer release. A package manager owns the files it installs, and a package
comes out later than the release it's made from, so a packaged PolyTerm shouldn't announce releases or
replace its own files.

**Put a file named `package-managed` beside the `PolyTerm` binary.** Its first line can be the package
manager's name, which PolyTerm shows to the user:

```bash
echo 'AUR' > /opt/polyterm/package-managed
```

- **The name is optional.** An empty file works too. The name is plain UTF-8 text of up to 40 characters.
- **If the file can't be read,** or its name can't be used, PolyTerm still counts as packaged.
- **The folder is the one the real binary is in,** not the one a symlink to it is in. In a macOS app that's
  `PolyTerm.app/Contents/MacOS`.

With the file there, PolyTerm never checks for updates by itself and doesn't ask whether it may. The user can
still ask for a check.

Flatpak and Snap packages don't need the file. PolyTerm recognises them by `FLATPAK_ID`, and by `SNAP` when it
runs from inside that folder.

Don't add the file to PolyTerm's own release files. `packaging/linux/aur/PKGBUILD` is an example of a package
that adds it.

## Turning off automatic checks without a package

Setting the environment variable `POLYTERM_NO_UPDATE_CHECK=1` also turns off automatic checks and the question
about them, for managed machines.
