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
| All | `SHA256SUMS` and its signature, `SHA256SUMS.sig`, added once an owner approves the signing |

PolyTerm finds and checks an update by these names, so changing one stops the versions people already have from
updating themselves. It also refuses a release that has no signed `SHA256SUMS`.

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
2. Wait for the Release workflow to make a draft release with generated notes, then
   [approve the signing](#approving-the-signing). Only people with write access to the repo can see a draft.
3. **Check the signature** against every file on the draft. This needs OpenSSL 3, so not macOS's own `openssl`.
   Run it from the root of the repo:
   ```bash
   gh release download vX.Y.Z --dir release-check
   openssl pkeyutl -verify -rawin -pubin -inkey packaging/release-keys/main.pem \
     -in release-check/SHA256SUMS -sigfile release-check/SHA256SUMS.sig
   (cd release-check && sha256sum -c SHA256SUMS)
   ```
   It must say `Signature Verified Successfully`, then `OK` for all seven packages. Don't publish without this:
   PolyTerm won't install an update whose signature or checksum is wrong or missing. Delete `release-check` after
   step 5.
4. **Check the draft's assets,** not just that the run was green. Confirm the Linux tarball in
   `release-check` contains `install.sh`, `MANIFEST.txt`, `share/applications/polyterm.desktop` and
   `share/icons/hicolor/`, and that `cli/`, `mcp/` and `licenses/` are present. Confirm the Windows zip and
   the macOS tarballs have `MANIFEST.txt` too. Without it (and on Linux, without `install.sh`), those copies won't be
   able to update themselves. `LICENSE.txt` should be beside the app in each. Check the file names and counts in the table above.
5. **Check the MSI's screens** on Windows 11. The workflow has already installed, upgraded and uninstalled both kinds,
   but only as an administrator and without the screens. Open the draft's MSI on a standard account and install it with
   "Just me": Windows mustn't ask for permission. Then do "Everyone", which must ask once.
6. **Add the notes:** `gh release edit vX.Y.Z --notes-file <file>` (this doesn't trigger a build).
7. **Publish it,** with a discussion for people to comment in:
   `gh release edit vX.Y.Z --draft=false --discussion-category Announcements`. **This can't be undone:** from then on
   its files and tag can't be changed ([immutable releases](#if-the-release-is-already-published)). Then check that
   `gh release view` (no tag, so the latest release) shows the new version, that `gh release verify vX.Y.Z` says it's
   immutable, and that the discussion is there: `gh api repos/{owner}/{repo}/releases/latest --jq .discussion_url`.

Don't make the release on GitHub's website before pushing the tag. That publishes it with no files.

### Approving the signing

The `Sign checksums (needs approval)` job (`sign-checksums`) waits until an approver lets it use the signing key. One approver is enough, and it can
be the person who pushed the tag, so one owner can get a release out alone.

1. **Check what you're approving:** the run is for the tag you expect, and that tag is on `main`. Anyone who can
   push a tag can start this job, with their own version of the workflow. After `git fetch origin --tags`,
   `git merge-base --is-ancestor vX.Y.Z origin/main && echo ok` must print `ok`.
2. Open the run on GitHub, choose **Review deployments**, tick `release-signing` and approve.

If you reject it, the draft stays unsigned. To sign it after all, run the failed job again and approve that.

### If the release is already published

The repository has **immutable releases** turned on (Settings > General > Releases), from the release after v1.5.0. Once
a release is published, GitHub doesn't let anyone change, add or delete its files, or move its tag. Its title and
notes can still be edited. The workflow's `Draft GitHub Release` and `Sign checksums (needs approval)` jobs fail on a published
release.

So if something is wrong with the files, put the fix in a new version. Until that's out, stop PolyTerm offering the
bad one by making the version before it the latest again: `gh release edit vA.B.C --latest`.

Don't delete a published release to start again: its tag name can never be used a second time.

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

(The Windows winget manifests in `packaging/windows/winget/` are likewise kept in the repo as
placeholders and are not yet submitted to `microsoft/winget-pkgs`; see
[their README](../packaging/windows/winget/README.md).)

## The WiX version

WiX builds the MSI, at the version in `.config/dotnet-tools.json`. `packaging/windows/build-msi.ps1` restores that
version and uses it whatever folder it's run from, so there's nothing to install. A pull request that changes the
version runs the release dry run, which builds, validates and installs the MSI.

**A new major version** has its own licence terms (EULA), so `build-msi.ps1` refuses it until somebody has read them
and changed the script to accept them.

## The signing key

PolyTerm trusts two Ed25519 public keys, both in `packaging/release-keys`. An update signed with either is accepted.

| Key | Private half |
|---|---|
| `main.pem` | The `RELEASE_SIGNING_KEY` secret of the `release-signing` environment, with a backup in a shared vault |
| `spare.pem` | Only in the shared vault, never on GitHub until it's needed |

The private keys are stored as base64 of the PKCS#8 DER form, on one line. Never print one or paste it into a chat.

The `release-signing` environment (Settings > Environments) keeps the key away from everything but an approved
release. Only `v*` tags can use it, so branches, pull requests and dry runs can't, and administrators can't bypass
the approval.

**Adding or removing an approver.** Change **Required reviewers** in the environment's settings (six at most).
Leave "Prevent self-review" off, or an owner can't release alone. An approver also needs access to the vault to
replace the key. If someone who could read the keys leaves, replace them.

**Replacing the key,** if the main one is lost or may have leaked:

1. Set the environment's `RELEASE_SIGNING_KEY` to the **spare** private key. Every PolyTerm that can update itself
   already trusts it, so releases carry on. If the key may have leaked, delete the old private key too.
2. Make a new key pair. Its private half goes straight into the vault:
   `openssl genpkey -algorithm ed25519 -outform DER | openssl base64 -A` piped into the vault's own tool.
3. Rename `spare.pem` to `main.pem`, replacing the old one, and add the new public key as `spare.pem`. The next
   release then trusts the new pair. Until people have that release, only the old spare works for them, so don't
   sign with the new key yet.

Versions released before the change still trust the old key. If it leaked, say so in the release notes and ask
people to update.

If both keys are lost, installed copies can't update themselves, and people have to download the next release by
hand.

**Attestations.** Each package also gets a GitHub artifact attestation, which shows that this repository's workflow
built it: `gh attestation verify <file> --repo pipedream-studios/PolyTerm`. It's an extra check for people and
packagers. PolyTerm doesn't use it.

## Release notes

The title is `PolyTerm vX.Y.Z`. The body is:

- `## Highlights in vX.Y.Z`, with `###` groups by area, in plain user-facing British English
- "Worth knowing when upgrading", only if there is something to say
- "Behind the scenes"
- then GitHub's generated "What's Changed" list (once, the full one) and the Full Changelog link

Check each claim against the tagged code and the asset contents, not against the README or pull request
titles. Credit an outside reporter in the highlight and on the changelog line.

Public text in this repo (release notes, issues, pull requests, commits) names no individual.
