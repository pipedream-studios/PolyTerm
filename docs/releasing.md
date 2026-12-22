# Releasing PolyTerm

The steps for cutting a release, in order. Track each release as an issue ("Bump the version to X.Y.Z
for release", as in #436, #537 and #586) and tick these off in it.

A release is a version tag (`vX.Y.Z`) on `main`. Pushing the tag runs `.github/workflows/release.yml`,
which builds, tests and smoke-tests every platform and makes a **draft** GitHub Release with these assets.
It goes public when you publish the draft (step 2), with its notes and files already in place:

| Platform | Assets |
|---|---|
| Windows (x64) | `PolyTerm-<version>-win-x64.zip`, `PolyTerm-<version>-win-x64.msi` |
| Linux (x64) | `PolyTerm-<version>-linux-x64.tar.gz` |
| macOS | `PolyTerm-<version>-osx-x64.tar.gz`, `-osx-arm64.tar.gz`, and a `.dmg` for each |

## 1. Before tagging

1. **Bump the version.** Set `Version` and `InformationalVersion` in `Directory.Build.props`, and merge
   that to `main` by pull request. `release.yml` fails the build if the tag and this version disagree.
2. **Keep the AUR `PKGBUILD` in step.** Set `pkgver` in `packaging/linux/aur/PKGBUILD` to the same version
   and `pkgrel=1`, in the same pull request as the version bump. Leave `sha256sums` as the placeholder:
   the real hash exists only after the release (step 3). This is cheap, and it means publishing to the
   AUR later is only step 3.
3. **Dry run.** Run the Release workflow by hand on `main` (`gh workflow run release.yml --ref main`).
   A manual run builds everything and uploads build artifacts but publishes nothing. Wait for it to
   pass: the tag run has the same jobs.
4. **Release notes.** Draft them now (step 2 uses them). Format: [Release notes](#release-notes).

## 2. Tag and publish

1. `git tag vX.Y.Z` on the merged version-bump commit, then `git push origin vX.Y.Z`.
2. Wait for the Release workflow to finish. It makes a draft release with generated notes. Only people with
   write access to the repo can see a draft.
3. **Check the draft's assets,** not just that the run was green. Get the Linux tarball with
   `gh release download vX.Y.Z --pattern '*linux*'` and confirm it contains `install.sh`, `MANIFEST.txt`,
   `share/applications/polyterm.desktop` and `share/icons/hicolor/`, and that `cli/`, `mcp/` and
   `licenses/` are present. Check the file names and counts in the table above.
4. **Add the notes:** `gh release edit vX.Y.Z --notes-file <file>` (this doesn't trigger a build).
5. **Publish it:** `gh release edit vX.Y.Z --draft=false`. Then check that `gh release view` (no tag, so the
   latest release) shows the new version.

Don't make the release on GitHub's website before pushing the tag. That publishes it with no files.

### If the release is already published

The workflow won't change a published release, because people may have downloaded its files, so its
`Draft GitHub Release` job fails. If the release went out by mistake and nobody should have its files yet,
turn it back into a draft with `gh release edit vX.Y.Z --draft`, run the failed job again, then carry on from
step 3 above. Otherwise leave it, and put the fix in a new version.

## 3. After the release: update the AUR package (not done yet)

Decided 2026-12-21: PolyTerm isn't published to the AUR yet, so **skip this step for now**. The
`PKGBUILD` and instructions are kept so it can be turned on later. Once it is published, this step is
needed on every release.

The AUR package `polyterm-bin` installs the published Linux tarball, so it can only be updated once
that tarball exists, and it needs the real hash of the published file (not a local build). On an
Arch-based machine, in `packaging/linux/aur/`, follow
[its README](../packaging/linux/aur/README.md): `updpkgsums`, `makepkg -si`, `namcap`, a launch check
of `polyterm --version`, `polyterm-gui` and `polyterm-mcp`, then `makepkg --printsrcinfo > .SRCINFO` and
push `PKGBUILD` and `.SRCINFO` to `ssh://aur@aur.archlinux.org/polyterm-bin.git`.

The AUR repository is separate from this one, so it has its own commit history. The real hash is not
committed back here: the copy of `PKGBUILD` in this repo keeps its placeholder, so a pull request can't
leave a stale hash behind for the next release.

## Release notes

The title is `PolyTerm vX.Y.Z`. The body is:

- `## Highlights in vX.Y.Z`, with `###` groups by area, in plain user-facing British English
- "Worth knowing when upgrading", only if there is something to say
- "Behind the scenes"
- then GitHub's generated "What's Changed" list (once, the full one) and the Full Changelog link

Check each claim against the tagged code and the asset contents, not against the README or pull request
titles. Credit an outside reporter in the highlight and on the changelog line.

Public text in this repo (release notes, issues, pull requests, commits) names no individual.
