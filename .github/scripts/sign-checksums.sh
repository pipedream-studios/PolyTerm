#!/usr/bin/env bash
#
# Writes SHA256SUMS for a release's packages and signs it with the release key (issue #689). PolyTerm checks both
# before it installs an update. The signature, SHA256SUMS.sig, is the raw 64-byte Ed25519 signature.
#
# The private key comes from RELEASE_SIGNING_KEY, as base64 of its PKCS#8 DER form. The signature is then checked
# against the public keys in packaging/release-keys, so a release can't be signed with a key PolyTerm doesn't trust.
#
# Usage (with RELEASE_SIGNING_KEY set; needs OpenSSL 3):
#   sign-checksums.sh <tag> <folder with the packages>

set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "Usage: $0 <tag> <folder>" >&2
  exit 2
fi
if [[ -z "${RELEASE_SIGNING_KEY:-}" ]]; then
  echo "Error: RELEASE_SIGNING_KEY isn't set." >&2
  exit 1
fi
tag="$1"
folder="$2"
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
public_keys="$(cd "$scripts/../../packaging/release-keys" && pwd)"

# shellcheck source=.github/scripts/release-files.sh
source "$scripts/release-files.sh"
release_files "${tag#v}" "$folder"

cd "$folder"
rm -f SHA256SUMS SHA256SUMS.sig
sha256sum "${files[@]##*/}" > SHA256SUMS

# openssl can only sign from a key file, so the key is on disk for as long as that takes.
umask 077
key="$(mktemp)"
trap 'rm -f "$key"' EXIT
if ! printf '%s' "$RELEASE_SIGNING_KEY" | openssl base64 -d -A > "$key" ||
   ! openssl pkeyutl -sign -rawin -inkey "$key" -keyform DER -in SHA256SUMS -out SHA256SUMS.sig; then
  rm -f SHA256SUMS.sig
  echo "Error: couldn't sign SHA256SUMS. Is RELEASE_SIGNING_KEY the whole key?" >&2
  exit 1
fi
rm -f "$key"
chmod 644 SHA256SUMS.sig

for public_key in "$public_keys"/*.pem; do
  if openssl pkeyutl -verify -rawin -pubin -inkey "$public_key" -in SHA256SUMS -sigfile SHA256SUMS.sig > /dev/null 2>&1; then
    echo "Signed SHA256SUMS for $tag with the key in $(basename "$public_key"):"
    cat SHA256SUMS
    exit 0
  fi
done

rm -f SHA256SUMS.sig
echo "Error: the signature matches none of the public keys in packaging/release-keys, so it was thrown away." >&2
exit 1
