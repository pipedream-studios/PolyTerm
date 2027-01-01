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

## Licence notices

PolyTerm's own licence, the GPL, is `LICENSE.txt` beside the `PolyTerm` binary in every package. It's a copy of the
repository's `LICENSE`, and publishing fails without it.

Every package also has the notices of the third-party libraries in it, in its `licenses` folder. Keep that folder and
`LICENSE.txt` in a package you make.

| Library | Licence | In |
| --- | --- | --- |
| .NET runtime, and Microsoft's .NET packages | MIT, except two Windows files (`dotnet-windows-NOTICE.txt`) | All |
| Avalonia, `Avalonia.Controls.WebView`, MicroCom | MIT | All |
| ANGLE | BSD 3-Clause | Windows |
| Windows Terminal's console layer (`conpty.dll`, `OpenConsole.exe`) | MIT. The parts in it have others, listed in its `-NOTICE.txt` | Windows |
| SkiaSharp and HarfBuzzSharp, with the native Skia and HarfBuzz | MIT. The native parts have others, listed in the `-NOTICE.txt` files | All |
| SSH.NET, BouncyCastle, `MarcusW.VncClient`, `Tmds.DBus.Protocol`, CommunityToolkit.Mvvm | MIT | All |
| Serilog, SQLitePCLRaw | Apache 2.0 | All |
| SQLite | Public domain | All |
| libjpeg-turbo | IJG and BSD 3-Clause | All |
| libspng | BSD 2-Clause and libpng 2.0 | Windows and macOS (licence shipped in all) |
| zlib | zlib | All |
| FreeRDP, OpenSSL | Apache 2.0 | Windows and macOS. Linux uses the distribution's |
| cJSON | MIT | Windows and macOS |
| Lucide icons | ISC, some MIT | All |
| Inter, Cascadia Mono, Fira Code, IBM Plex Mono, JetBrains Mono, Source Code Pro | OFL 1.1 | All |
| Hack | MIT and Bitstream Vera | All |

**What they ask for:** MIT, ISC, BSD, OFL and Bitstream Vera want their copyright notice and licence text shipped.
Apache 2.0 wants its text, and the library's `NOTICE` file if it has one. IJG wants the credit that's in the README and
in its notice. zlib, libpng and SQLite ask for nothing in a program that only ships the built library, but their
notices are there too.

### When publishing says "No licence notice for …"

`src/ThirdPartyNotices.targets` compares the libraries `dotnet publish` puts in a package with the notices in it: the
NuGet packages, the .NET runtime, and the vcpkg libraries in the Windows and macOS packages. It fails if one is
missing.

- **The library comes with its own licence file:** the build copies it from the NuGet package, or from vcpkg's
  `share/<port>/copyright`, so there's nothing to add.
- **It doesn't:** take the licence from the library's repository, at the version shipped, and add it as
  `src/PolyTerm.App/Assets/<name>-LICENSE.txt`. Add its `NOTICE`, if it has one, as `<name>-NOTICE.txt`.
- **It shares another package's notice,** as `Avalonia.*` does: add it to the ones in the targets file.

A file in `Assets` is used instead of the library's own, so check it when you update that library. The check can't see
fonts, icons or the Linux `libturbojpeg.so`: add those notices by hand.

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

## Building PolyTerm's own packages

The scripts under `packaging/` build PolyTerm's official release artifacts (wired into
`.github/workflows/release.yml`):

- **Windows (`packaging/windows/`):** `checkout-vcpkg.ps1` fetches the pinned native dependencies,
  `build-portable-zip.ps1` builds the portable zip (including `test-hardening.ps1`,
  `test-rdp-legacy-crypto.ps1`, and `test-turbojpeg.ps1` checks), and `build-msi.ps1` builds the
  dual-scope MSI via the pinned WiX tool (`wix.ps1`, verified by `test-msi.ps1`).
- **Linux (`packaging/linux/`):** `build-turbojpeg.sh` builds `libjpeg-turbo`, and
  `build-portable-tarball.sh` builds the tarball with `install.sh` (which supports `--system`,
  `--uninstall`, and atomic rollback). `aur/PKGBUILD` packages that tarball for Arch Linux.
- **macOS (`packaging/macos/`):** `build-native-shims.sh` builds the universal PTY shim, FreeRDP
  shim, and `libjpeg-turbo`; `build-portable-tarball.sh` and `build-app-dmg.sh` build the
  `osx-arm64` and `osx-x64` packages (with `--rid` and `--smoke-test`).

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
