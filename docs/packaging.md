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

## The Linux install record

`install.sh` writes `install-record.txt` into the install folder, with the folders it used. An update then runs the
new version's `install.sh` with the same ones. A plain extracted tarball has no record, so PolyTerm swaps its whole
folder for the new version's. It does neither when the folder has files in it that `MANIFEST.txt` doesn't list.

```
# Written by install.sh. PolyTerm uses it to update with the same folders.
format=1
system=0
install-dir=/home/user/.local/opt/polyterm
bin-dir=/home/user/.local/bin
data-dir=/home/user/.local/share
```

- **Values are taken literally** up to the end of the line, with no quoting or escapes.
- **`install-dir` is where it was installed.** If that isn't the folder the record is in, the folder was moved
  or copied, and the record no longer applies. PolyTerm then treats it as an extracted tarball.
- `install.sh` adds the record to the installed `MANIFEST.txt`, so it doesn't count as an extra file.

Packages shouldn't include it.

## How PolyTerm knows its Windows or macOS install

- **MSI:** it writes its folder to `InstallFolder` in `Software\PolyTerm`, under `HKLM` when it's installed for
  everyone and `HKCU` when it's for just one user. A PolyTerm running from either folder updates itself with the new
  MSI, for the same people. Any other copy counts as portable.
  One that's for just one user also asks Windows Installer for a PolyTerm that's installed for everyone, by the MSI's
  `UpgradeCode`, and offers to uninstall it (`EveryoneCopy.cs`). The registry record can't tell it, because PolyTerm 1.4
  and older didn't write one.
- **`PolyTerm.app`:** a PolyTerm running from `Contents/MacOS` in an app updates itself with the new `.dmg`. On macOS,
  any other copy counts as portable.
- **Portable zip or macOS tarball:** `MANIFEST.txt` lists every file in it. PolyTerm swaps the whole
  folder for the new version's, so it only does that when the folder has nothing else in it. Without the list, it doesn't update itself.
