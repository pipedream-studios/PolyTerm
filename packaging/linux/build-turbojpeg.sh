#!/usr/bin/env bash
#
# Builds libturbojpeg.so (from pinned libjpeg-turbo source) at the path PolyTerm.Protocols.Vnc.csproj's
# Exists() check looks for:
#   native/libturbojpeg/build/libturbojpeg.so
#
# Called automatically by packaging/linux/build-portable-tarball.sh when the target RID matches this
# machine's architecture, and runnable standalone before `dotnet build` / `dotnet test`.
#
# Why build from source instead of linking a system package: Debian/Ubuntu runtime packages only ship
# the versioned filename (libturbojpeg.so.0), which MarcusW.VncClient's NativeLibrary.TryLoad("turbojpeg")
# does not probe, and shipping a self-contained libturbojpeg.so next to the app works across Linux
# distributions without requiring users to install libturbojpeg0-dev (issue #371).
#
# The built library is cached under ~/.cache/polyterm/libjpeg-turbo-<version>-<rid> so repeat runs
# skip compilation. Prerequisites: curl, tar, sha256sum, cmake, a C compiler, binutils, and make.
#
# Usage:
#   ./build-turbojpeg.sh [--rid linux-x64|linux-arm64]

set -euo pipefail

RID="linux-x64"
while [[ $# -gt 0 ]]; do
  case "$1" in
    --rid) RID="$2"; shift 2 ;;
    *) echo "Unknown argument: $1" >&2; exit 1 ;;
  esac
done

HOST_ARCH="$(uname -m)"
RID_ARCH=""
case "$RID" in
  linux-x64) RID_ARCH="x86_64" ;;
  linux-arm64) RID_ARCH="aarch64" ;;
  *) echo "Unsupported RID '$RID' (expected linux-x64 or linux-arm64)." >&2; exit 1 ;;
esac

if [[ "$RID_ARCH" != "$HOST_ARCH" ]]; then
  echo "Cannot build native libturbojpeg.so for RID '$RID' ($RID_ARCH) on host architecture '$HOST_ARCH'." >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
OUT_DIR="$REPO_ROOT/native/libturbojpeg/build"
OUT_LIB="$OUT_DIR/libturbojpeg.so"

# At least the version in native/PolyTerm-rdp-shim/vcpkg.json's pinned baseline: the "vcpkg advisories"
# workflow reads the next line and fails if it's older. To update it: "Updating FreeRDP" in docs/testing.md.
LIBJPEG_TURBO_VERSION="3.2.1"
LIBJPEG_TURBO_SHA256="c27ad72a68da151177929aa969ae773a2da5ac2af9ce946079314fdac8cece7f"
CACHE_DIR="$HOME/.cache/polyterm/libjpeg-turbo-$LIBJPEG_TURBO_VERSION-$RID"
CACHED_LIB="$CACHE_DIR/libturbojpeg.so"

# Prints a library's search path (RPATH or RUNPATH), if it has one. The loader reads an empty entry in it as
# the current folder.
search_path() {
  LC_ALL=C readelf -dW "$1" | sed -n -E '/\((RPATH|RUNPATH)\)/p'
}

# Copies cached before #790 have a search path, and the cache folder is named only after the version.
if [[ -f "$CACHED_LIB" ]]; then
  cached_path="$(search_path "$CACHED_LIB")"
  if [[ -n "$cached_path" ]]; then
    echo "== The cached libturbojpeg.so has a library search path, so it will be rebuilt =="
    rm -f "$CACHED_LIB"
  fi
fi

if [[ ! -f "$CACHED_LIB" ]]; then
  echo "== Building libjpeg-turbo $LIBJPEG_TURBO_VERSION ($RID) into $CACHE_DIR =="
  WORK="$(mktemp -d)"
  trap 'rm -rf "$WORK"' EXIT

  URL="https://github.com/libjpeg-turbo/libjpeg-turbo/releases/download/$LIBJPEG_TURBO_VERSION/libjpeg-turbo-$LIBJPEG_TURBO_VERSION.tar.gz"
  curl -fsSL "$URL" -o "$WORK/libjpeg-turbo.tar.gz"
  echo "$LIBJPEG_TURBO_SHA256  $WORK/libjpeg-turbo.tar.gz" | sha256sum -c -
  tar -xzf "$WORK/libjpeg-turbo.tar.gz" -C "$WORK"

  cmake -S "$WORK/libjpeg-turbo-$LIBJPEG_TURBO_VERSION" -B "$WORK/build" \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_SKIP_RPATH=ON \
    -DENABLE_SHARED=ON \
    -DENABLE_STATIC=OFF \
    -DWITH_TURBOJPEG=ON \
    -DWITH_TOOLS=OFF \
    -DWITH_TESTS=OFF
  cmake --build "$WORK/build" --target turbojpeg -j"$(nproc)"

  mkdir -p "$CACHE_DIR"
  # Copy dereferenced (-L) so the output is a standalone ELF shared object, not a symlink to a
  # versioned sibling file.
  cp -L "$WORK/build/libturbojpeg.so" "$CACHED_LIB"
  rm -rf "$WORK"
  trap - EXIT
else
  echo "== Using cached libturbojpeg.so ($LIBJPEG_TURBO_VERSION, $RID) from $CACHED_LIB =="
fi

mkdir -p "$OUT_DIR"
cp "$CACHED_LIB" "$OUT_LIB"

echo "== Verifying libturbojpeg.so =="
foreign="$(ldd "$OUT_LIB" | awk '/=>/ {print $1}' | grep -v -E '^(libc\.so|libm\.so|libgcc_s\.so|libpthread\.so|libdl\.so|librt\.so)' || true)"
if [[ -n "$foreign" ]]; then
  echo "libturbojpeg.so links unexpected non-system libraries:" >&2
  echo "$foreign" >&2
  exit 1
fi

lib_path="$(search_path "$OUT_LIB")"
if [[ -n "$lib_path" ]]; then
  echo "libturbojpeg.so has a library search path, which it must not have:" >&2
  echo "$lib_path" >&2
  exit 1
fi

syms="$(nm -D --defined-only "$OUT_LIB")"
for sym in tjInitDecompress tjDestroy tjDecompressHeader3 tjDecompress2 tjGetErrorStr; do
  if ! grep -qE " ${sym}(@@|\$)" <<<"$syms"; then
    echo "libturbojpeg.so is missing expected exported symbol $sym" >&2
    exit 1
  fi
done

echo "Verified $OUT_LIB ($(du -h "$OUT_LIB" | cut -f1))."
