#!/usr/bin/env bash
#
# Attaches the built packages to a draft GitHub Release for a tag, making the draft if there isn't one (issue #684).
# Nobody outside the project sees a release before it's published, so it can be published with its notes and
# every file in place. Publishing is a step of its own: docs/releasing.md.
#
# Safe to run again while the release is a draft: files with the same name are replaced. A release that is
# already published is left alone, because people may have downloaded its files.
#
# Usage (with GH_TOKEN set, or gh logged in):
#   draft-release.sh <owner/repo> <tag> <folder with the packages>

set -euo pipefail

if [[ $# -ne 3 ]]; then
  echo "Usage: $0 <owner/repo> <tag> <folder>" >&2
  exit 2
fi
repo="$1"
tag="$2"
folder="$3"
version="${tag#v}"

scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=.github/scripts/release-files.sh
source "$scripts/release-files.sh"
release_files "$version" "$folder"

# Only "not found" means there is no release. Anything else, such as GitHub not answering, must not lead to a
# second draft for the same tag.
if state=$(gh release view "$tag" --repo "$repo" --json isDraft --jq .isDraft 2>&1); then
  case "$state" in
    true)
      echo "Attaching the packages to the draft release for $tag."
      gh release upload "$tag" "${files[@]}" --clobber --repo "$repo"
      ;;
    false)
      echo "Error: the release for $tag is already published, so its files were not changed." >&2
      echo "See 'If the release is already published' in docs/releasing.md." >&2
      exit 1
      ;;
    *)
      echo "Error: didn't understand what gh said about the release for $tag: $state" >&2
      exit 1
      ;;
  esac
elif [[ "$state" == *"release not found"* ]]; then
  echo "Making a draft release for $tag."
  gh release create "$tag" "${files[@]}" --draft --verify-tag --title "PolyTerm $tag" --generate-notes --repo "$repo"
else
  echo "Error: couldn't look up the release for $tag: $state" >&2
  exit 1
fi

echo "The release for $tag is a draft. Next, approve the signing job: docs/releasing.md."
