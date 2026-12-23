# shellcheck shell=bash
# Sourced by draft-release.sh and sign-checksums.sh, so the release's files and the signed list always match.
# The same list as the table in docs/releasing.md.

# Fills the `files` array with the packages for a version, and stops if any is missing or empty.
# Usage: release_files <version> <folder>
release_files() {
  local version="$1" folder="$2" name file
  files=()
  for name in win-x64.zip win-x64.msi linux-x64.tar.gz osx-x64.tar.gz osx-arm64.tar.gz osx-x64.dmg osx-arm64.dmg; do
    file="$folder/PolyTerm-$version-$name"
    if [[ ! -s "$file" ]]; then
      echo "Error: '$file' is missing or empty, so the release was not changed." >&2
      exit 1
    fi
    files+=("$file")
  done
}
