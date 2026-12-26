#!/usr/bin/env bash
#
# Builds a self-contained, no-installer-needed PolyTerm distribution for Linux (App + CLI) and
# tar.gz's it - the Linux counterpart to packaging/windows/build-portable-zip.ps1, and the first
# packaging deliverable for issue #72 ("No Linux/macOS packaging/publish scripts"). .deb/.rpm/AppImage
# are heavier lifts, deliberately scoped separately per that issue's own suggested phasing - this is
# just the cheapest first step, parity with what Windows already has.
#
# Unlike the Windows script, App and CLI don't need separate subfolders to avoid a filename collision
# - PolyTerm.App's AssemblyName is "PolyTerm", PolyTerm.Cli's is "polyterm", and Linux filesystems are
# case-sensitive (unlike Windows' default NTFS, where PolyTerm.exe and polyterm.exe are literally the
# same file). Kept separate anyway (App at the tarball root, CLI under cli/) purely for a consistent,
# predictable layout that matches the Windows zip's own structure - same reason, not the same bug.
#
# The native RDP shim (native/PolyTerm-rdp-shim) is NOT built by this script, matching
# build-portable-zip.ps1's own division of responsibility: PolyTerm.Protocols.RdpFreerdp.csproj's own
# MSBuild content-copy only picks up the shim if it's already built at native/PolyTerm-rdp-shim/build
# by the time `dotnet publish` runs (see that .csproj's own comment) - build it first (cmake, or the
# portable-ubuntu CI job's own steps) if you want RDP to actually work in the packaged output, same as
# release.yml's Windows jobs do for their own platform.
#
# Usage:
#   ./build-portable-tarball.sh [--rid linux-x64|linux-arm64] [--smoke-test] [--install [--system]]
#   ./build-portable-tarball.sh --uninstall [--system]

set -euo pipefail

RID="linux-x64"
SMOKE_TEST=0
INSTALL=0
SYSTEM=0
UNINSTALL=0

usage() {
  cat <<'EOF'
Usage:
  ./build-portable-tarball.sh [--rid linux-x64|linux-arm64] [--smoke-test] [--install [--system]]
  ./build-portable-tarball.sh --uninstall [--system]

Options:
  --rid RID      Target runtime identifier (default: linux-x64)
  --smoke-test   Verify packaged CLI, GUI (under xvfb-run), and install.sh round-trip
  --install      Install the built package after building (via install.sh)
  --system       With --install or --uninstall, target /opt/polyterm and /usr/local
  --uninstall    Remove an existing installation without rebuilding
  -h, --help     Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --rid) RID="$2"; shift 2 ;;
    --smoke-test) SMOKE_TEST=1; shift ;;
    --install) INSTALL=1; shift ;;
    --system) SYSTEM=1; shift ;;
    --uninstall) UNINSTALL=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown argument: $1" >&2; usage >&2; exit 1 ;;
  esac
done

if [[ "$INSTALL" -eq 1 && "$UNINSTALL" -eq 1 ]]; then
  echo "Error: --install and --uninstall cannot be combined." >&2
  exit 1
fi
if [[ "$SYSTEM" -eq 1 && "$INSTALL" -eq 0 && "$UNINSTALL" -eq 0 ]]; then
  echo "Error: --system requires --install or --uninstall." >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if [[ "$UNINSTALL" -eq 1 ]]; then
  UNINSTALL_ARGS=(--uninstall)
  [[ "$SYSTEM" -eq 1 ]] && UNINSTALL_ARGS+=(--system)
  exec "$SCRIPT_DIR/install.sh" "${UNINSTALL_ARGS[@]}"
fi

REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
OUT_DIR="$SCRIPT_DIR/publish/$RID"
STAGE_DIR="$OUT_DIR/PolyTerm"
CLI_DIR="$STAGE_DIR/cli"
MCP_DIR="$STAGE_DIR/mcp"

HOST_ARCH="$(uname -m)"
RID_ARCH=""
case "$RID" in
  linux-x64) RID_ARCH="x86_64" ;;
  linux-arm64) RID_ARCH="aarch64" ;;
esac

if [[ "$INSTALL" -eq 1 && "$RID_ARCH" != "$HOST_ARCH" ]]; then
  echo "Error: cannot --install RID '$RID' ($RID_ARCH) on host architecture '$HOST_ARCH'." >&2
  exit 1
fi
if [[ "$INSTALL" -eq 1 && "$SYSTEM" -eq 1 && "$EUID" -ne 0 ]]; then
  echo "Error: --install --system requires root privileges (try: sudo $0 --install --system, or build first and run sudo $STAGE_DIR/install.sh --system)." >&2
  exit 1
fi

echo "== Reading version from Directory.Build.props =="
VERSION=$(dotnet msbuild "$REPO_ROOT/src/PolyTerm.App/PolyTerm.App.csproj" -getProperty:Version -nologo)
echo "Version: $VERSION"

rm -rf "$OUT_DIR"
mkdir -p "$STAGE_DIR" "$CLI_DIR" "$MCP_DIR"

# Build TurboJPEG (libturbojpeg.so) before dotnet publish when the RID matches this host so
# PolyTerm.Protocols.Vnc.csproj copies it into the tarball (issue #371). Runs even if the file is there, or
# a checkout built before an update would package the old version. The script caches each version it builds.
if [[ "$RID_ARCH" == "$HOST_ARCH" ]]; then
  "$SCRIPT_DIR/build-turbojpeg.sh" --rid "$RID"
elif [[ ! -f "$REPO_ROOT/native/libturbojpeg/build/libturbojpeg.so" ]]; then
  echo "WARNING: native/libturbojpeg/build/libturbojpeg.so not found and RID '$RID' ($RID_ARCH) doesn't match host ($HOST_ARCH); skipping TurboJPEG build."
fi

echo "== Publishing PolyTerm.App ($RID, self-contained) =="
dotnet publish "$REPO_ROOT/src/PolyTerm.App/PolyTerm.App.csproj" \
  -c Release -r "$RID" --self-contained true \
  -o "$STAGE_DIR"

echo "== Publishing PolyTerm.Cli ($RID, self-contained) into cli/ =="
dotnet publish "$REPO_ROOT/src/PolyTerm.Cli/PolyTerm.Cli.csproj" \
  -c Release -r "$RID" --self-contained true \
  -o "$CLI_DIR"

echo "== Publishing PolyTerm.Mcp ($RID, self-contained) into mcp/ =="
dotnet publish "$REPO_ROOT/src/PolyTerm.Mcp/PolyTerm.Mcp.csproj"   -c Release -r "$RID" --self-contained true   -o "$MCP_DIR"

chmod +x "$STAGE_DIR/PolyTerm" "$CLI_DIR/polyterm" "$MCP_DIR/polyterm-mcp"

echo "== Staging Linux install script, desktop entry, and hicolor icons =="
install -m 755 "$SCRIPT_DIR/install.sh" "$STAGE_DIR/install.sh"
install -Dm 644 "$SCRIPT_DIR/polyterm.desktop" "$STAGE_DIR/share/applications/polyterm.desktop"
python3 "$SCRIPT_DIR/extract-ico-pngs.py" \
  "$REPO_ROOT/src/PolyTerm.App/Assets/app.ico" \
  "$STAGE_DIR/share/icons/hicolor" \
  polyterm

echo "== Writing MANIFEST.txt =="
rm -f "$STAGE_DIR/MANIFEST.txt"
(cd "$STAGE_DIR" && find . -mindepth 1 ! -path './MANIFEST.txt' \( -type f -o -type l \) -printf '%P\n' | LC_ALL=C sort) > "$STAGE_DIR/MANIFEST.txt"

if [[ -f "$STAGE_DIR/libturbojpeg.so" ]]; then
  echo "Included libturbojpeg.so ($(du -h "$STAGE_DIR/libturbojpeg.so" | cut -f1))"
else
  echo "WARNING: libturbojpeg.so not included - VNC will fall back to ZRLE."
fi

if [[ "$SMOKE_TEST" -eq 1 ]]; then
  if [[ "$RID_ARCH" == "$HOST_ARCH" && ! -f "$STAGE_DIR/libturbojpeg.so" ]]; then
    echo "libturbojpeg.so not found at $STAGE_DIR/libturbojpeg.so - TurboJPEG packaging is broken." >&2
    exit 1
  fi
  if [[ ! -f "$STAGE_DIR/licenses/libjpeg-turbo-LICENSE.txt" ]]; then
    echo "libjpeg-turbo-LICENSE.txt not found under $STAGE_DIR/licenses/." >&2
    exit 1
  fi
  for pkg_asset in \
    "$STAGE_DIR/install.sh" \
    "$STAGE_DIR/MANIFEST.txt" \
    "$STAGE_DIR/share/applications/polyterm.desktop" \
    "$STAGE_DIR/share/icons/hicolor/256x256/apps/polyterm.png"
  do
    if [[ ! -f "$pkg_asset" ]]; then
      echo "Expected packaged desktop asset not found: $pkg_asset" >&2
      exit 1
    fi
  done

  echo "== Smoke-testing install.sh and --uninstall in a temporary prefix =="
  INSTALL_SMOKE_DIR="$(mktemp -d)"
  cleanup_install_smoke() { rm -rf "$INSTALL_SMOKE_DIR"; }
  trap cleanup_install_smoke EXIT
  "$STAGE_DIR/install.sh" \
    --install-dir "$INSTALL_SMOKE_DIR/opt/polyterm" \
    --bin-dir "$INSTALL_SMOKE_DIR/bin" \
    --data-dir "$INSTALL_SMOKE_DIR/share"
  for link in polyterm polyterm-gui polyterm-mcp; do
    if [[ ! -L "$INSTALL_SMOKE_DIR/bin/$link" ]]; then
      echo "install.sh did not create expected symlink: $INSTALL_SMOKE_DIR/bin/$link" >&2
      exit 1
    fi
  done
  if [[ ! -f "$INSTALL_SMOKE_DIR/share/applications/polyterm.desktop" ]]; then
    echo "install.sh did not install polyterm.desktop." >&2
    exit 1
  fi
  if ! grep -Fxq "Exec=$INSTALL_SMOKE_DIR/bin/polyterm-gui" "$INSTALL_SMOKE_DIR/share/applications/polyterm.desktop"; then
    echo "Installed polyterm.desktop does not point Exec at $INSTALL_SMOKE_DIR/bin/polyterm-gui." >&2
    exit 1
  fi
  if command -v desktop-file-validate >/dev/null 2>&1; then
    desktop-file-validate "$INSTALL_SMOKE_DIR/share/applications/polyterm.desktop"
  fi
  if [[ ! -f "$INSTALL_SMOKE_DIR/share/icons/hicolor/256x256/apps/polyterm.png" ]]; then
    echo "install.sh did not install 256x256 hicolor icon." >&2
    exit 1
  fi
  if ! grep -Fxq "bin-dir=$INSTALL_SMOKE_DIR/bin" "$INSTALL_SMOKE_DIR/opt/polyterm/install-record.txt"; then
    echo "install.sh did not record the folders it used in install-record.txt." >&2
    exit 1
  fi

  echo "== Smoke-testing install.sh over an existing install, first with a failing move =="
  echo "old version" > "$INSTALL_SMOKE_DIR/opt/polyterm/licenses/libjpeg-turbo-LICENSE.txt"
  # A stand-in mv that refuses to move the new version into place, and passes everything else on.
  mkdir "$INSTALL_SMOKE_DIR/fake"
  cat > "$INSTALL_SMOKE_DIR/fake/mv" <<'EOF_MV'
#!/usr/bin/env bash
[[ "$1" == "-T" && "$2" == *"/.polyterm-install."* ]] && { echo "mv: failing on purpose" >&2; exit 1; }
exec "$REAL_MV" "$@"
EOF_MV
  chmod +x "$INSTALL_SMOKE_DIR/fake/mv"
  if REAL_MV="$(command -v mv)" PATH="$INSTALL_SMOKE_DIR/fake:$PATH" "$STAGE_DIR/install.sh" \
    --install-dir "$INSTALL_SMOKE_DIR/opt/polyterm" \
    --bin-dir "$INSTALL_SMOKE_DIR/bin" \
    --data-dir "$INSTALL_SMOKE_DIR/share" 2> "$INSTALL_SMOKE_DIR/failed-install.log"
  then
    echo "install.sh reported success although the new version couldn't be moved into place." >&2
    exit 1
  fi
  cat "$INSTALL_SMOKE_DIR/failed-install.log" >&2
  # Without this message the install failed before the old version was moved, so the test proved nothing.
  if ! grep -Fq "The previous version is back in" "$INSTALL_SMOKE_DIR/failed-install.log"; then
    echo "install.sh didn't get as far as putting the old version back." >&2
    exit 1
  fi
  if ! grep -Fxq "old version" "$INSTALL_SMOKE_DIR/opt/polyterm/licenses/libjpeg-turbo-LICENSE.txt"; then
    echo "install.sh didn't put the old version back after a failed install." >&2
    exit 1
  fi
  "$STAGE_DIR/install.sh" \
    --install-dir "$INSTALL_SMOKE_DIR/opt/polyterm" \
    --bin-dir "$INSTALL_SMOKE_DIR/bin" \
    --data-dir "$INSTALL_SMOKE_DIR/share"
  if ! cmp -s "$STAGE_DIR/licenses/libjpeg-turbo-LICENSE.txt" "$INSTALL_SMOKE_DIR/opt/polyterm/licenses/libjpeg-turbo-LICENSE.txt"; then
    echo "install.sh didn't replace the old version." >&2
    exit 1
  fi
  if [[ "$(ls -A "$INSTALL_SMOKE_DIR/opt")" != "polyterm" ]]; then
    echo "install.sh left temporary folders behind in $INSTALL_SMOKE_DIR/opt." >&2
    exit 1
  fi

  if [[ "$RID_ARCH" == "$HOST_ARCH" ]]; then
    SYMLINK_CLI_VERSION="$("$INSTALL_SMOKE_DIR/bin/polyterm" --version)"
    if [[ "$SYMLINK_CLI_VERSION" != *"$VERSION"* ]]; then
      echo "Symlinked polyterm --version ('$SYMLINK_CLI_VERSION') doesn't contain '$VERSION'." >&2
      exit 1
    fi
  fi
  "$INSTALL_SMOKE_DIR/opt/polyterm/install.sh" --uninstall \
    --install-dir "$INSTALL_SMOKE_DIR/opt/polyterm" \
    --bin-dir "$INSTALL_SMOKE_DIR/bin" \
    --data-dir "$INSTALL_SMOKE_DIR/share"
  if [[ -e "$INSTALL_SMOKE_DIR/opt/polyterm" || -L "$INSTALL_SMOKE_DIR/bin/polyterm" || -L "$INSTALL_SMOKE_DIR/bin/polyterm-gui" || -L "$INSTALL_SMOKE_DIR/bin/polyterm-mcp" || -e "$INSTALL_SMOKE_DIR/share/applications/polyterm.desktop" || -e "$INSTALL_SMOKE_DIR/share/icons/hicolor/256x256/apps/polyterm.png" ]]; then
    echo "install.sh --uninstall left files behind in $INSTALL_SMOKE_DIR." >&2
    exit 1
  fi
  cleanup_install_smoke
  trap - EXIT

  echo "== Smoke-testing the packaged cli/polyterm =="
  CLI_VERSION="$("$CLI_DIR/polyterm" --version)"
  echo "polyterm --version: $CLI_VERSION"
  if [[ -z "$CLI_VERSION" ]]; then
    echo "polyterm --version produced no output." >&2
    exit 1
  fi
  if [[ "$CLI_VERSION" != *"$VERSION"* ]]; then
    echo "polyterm --version ('$CLI_VERSION') doesn't contain the expected version ('$VERSION')." >&2
    exit 1
  fi

  if [[ "$RID_ARCH" != "$HOST_ARCH" ]]; then
    echo "== Skipping launch-based smoke test for PolyTerm.App: RID '$RID' ($RID_ARCH) doesn't match this machine's own architecture ($HOST_ARCH) =="
    if [[ ! -f "$STAGE_DIR/PolyTerm" ]]; then
      echo "PolyTerm not found at $STAGE_DIR/PolyTerm - publish is broken." >&2
      exit 1
    fi
    echo "Confirmed PolyTerm exists; cannot confirm it actually runs without matching hardware."
  elif command -v xvfb-run >/dev/null 2>&1; then
    # PolyTerm.App is a real GUI app (Avalonia) - needs an actual display to initialize, which a bare
    # CI runner doesn't have. xvfb-run provides a throwaway virtual framebuffer so this can be a real
    # launch test instead of just "the file exists" - matches this project's own "prove it actually
    # runs, don't just assume" testing discipline (see docs/testing.md if present).
    echo "== Smoke-testing the packaged PolyTerm under xvfb-run =="
    #
    # xvfb-run is a shell script that runs the app and Xvfb as its children, so killing it alone leaves
    # both running (issue #378). setsid puts all three in one process group, which is then stopped as a
    # whole. The app also gets its own MCP pipe in a throwaway folder, so it can't take over the pipe of a
    # PolyTerm that's already running, and so its socket file (the app doesn't remove it when killed)
    # goes with the folder.
    SMOKE_DIR="$(mktemp -d)"
    APP_PID=""
    stop_smoke_test() {
      if [[ -n "$APP_PID" ]]; then
        kill -TERM -- "-$APP_PID" 2>/dev/null || true
        wait "$APP_PID" 2>/dev/null || true
        for _ in $(seq 50); do
          kill -0 -- "-$APP_PID" 2>/dev/null || break
          sleep 0.2
        done
        kill -KILL -- "-$APP_PID" 2>/dev/null || true
        APP_PID=""
      fi
      rm -rf "$SMOKE_DIR"
    }
    trap stop_smoke_test EXIT
    POLYTERM_MCP_PIPE_NAME="$SMOKE_DIR/mcp.sock" setsid xvfb-run --auto-servernum "$STAGE_DIR/PolyTerm" &
    APP_PID=$!
    sleep 4
    if ! kill -0 "$APP_PID" 2>/dev/null; then
      echo "PolyTerm exited early - publish is broken, not packaging this." >&2
      exit 1
    fi
    echo "PolyTerm is running (PID $APP_PID) - looks healthy. Stopping it."
    stop_smoke_test
    trap - EXIT
  else
    echo "== Skipping launch-based smoke test for PolyTerm.App: xvfb-run not available (install the xvfb package for a real launch test) =="
    if [[ ! -f "$STAGE_DIR/PolyTerm" ]]; then
      echo "PolyTerm not found at $STAGE_DIR/PolyTerm - publish is broken." >&2
      exit 1
    fi
    echo "Confirmed PolyTerm exists; cannot confirm it actually runs without a display."
  fi
fi

TARBALL_PATH="$OUT_DIR/PolyTerm-$VERSION-$RID.tar.gz"
rm -f "$TARBALL_PATH"
echo "== Creating $TARBALL_PATH =="
tar -czf "$TARBALL_PATH" -C "$STAGE_DIR" .

SIZE_MB=$(du -m "$TARBALL_PATH" | cut -f1)
echo "== Done: $TARBALL_PATH (${SIZE_MB} MB) =="

if [[ "$INSTALL" -eq 1 ]]; then
  INSTALL_ARGS=()
  [[ "$SYSTEM" -eq 1 ]] && INSTALL_ARGS+=(--system)
  "$STAGE_DIR/install.sh" "${INSTALL_ARGS[@]}"
fi
