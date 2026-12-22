#!/usr/bin/env bash
#
# Installs or uninstalls a Linux portable PolyTerm distribution (issue #197).
#
# Shipped inside the release tarball and also invoked by build-portable-tarball.sh --install.
#
# Default (per-user):
#   App files:      ~/.local/opt/polyterm
#   Symlinks:       ~/.local/bin/{polyterm,polyterm-gui,polyterm-mcp}
#   Desktop entry:  ${XDG_DATA_HOME:-~/.local/share}/applications/polyterm.desktop
#   Icons:          ${XDG_DATA_HOME:-~/.local/share}/icons/hicolor/<size>/apps/polyterm.png
#
# With --system (run with sudo):
#   App files:      /opt/polyterm
#   Symlinks:       /usr/local/bin/{polyterm,polyterm-gui,polyterm-mcp}
#   Desktop entry:  /usr/local/share/applications/polyterm.desktop
#   Icons:          /usr/local/share/icons/hicolor/<size>/apps/polyterm.png
#
# Usage:
#   ./install.sh [--system] [--install-dir DIR] [--bin-dir DIR] [--data-dir DIR]
#   ./install.sh --uninstall [--system] [--install-dir DIR] [--bin-dir DIR] [--data-dir DIR]

set -euo pipefail

SYSTEM=0
UNINSTALL=0
CUSTOM_INSTALL_DIR=""
CUSTOM_BIN_DIR=""
CUSTOM_DATA_DIR=""

usage() {
  cat <<'EOF'
Usage:
  ./install.sh [options]
  ./install.sh --uninstall [options]

Options:
  --system             Install/uninstall system-wide under /opt/polyterm and /usr/local
  --uninstall          Remove an existing installation (keeps user settings in ~/.config/PolyTerm)
  --install-dir DIR    Override the app installation directory
  --bin-dir DIR        Override the symlink directory
  --data-dir DIR       Override the XDG data directory (applications/ and icons/)
  -h, --help           Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --system) SYSTEM=1; shift ;;
    --uninstall) UNINSTALL=1; shift ;;
    --install-dir)
      if [[ $# -lt 2 || -z "$2" ]]; then
        echo "Error: --install-dir requires a directory path." >&2
        exit 1
      fi
      CUSTOM_INSTALL_DIR="$2"
      shift 2
      ;;
    --bin-dir)
      if [[ $# -lt 2 || -z "$2" ]]; then
        echo "Error: --bin-dir requires a directory path." >&2
        exit 1
      fi
      CUSTOM_BIN_DIR="$2"
      shift 2
      ;;
    --data-dir)
      if [[ $# -lt 2 || -z "$2" ]]; then
        echo "Error: --data-dir requires a directory path." >&2
        exit 1
      fi
      CUSTOM_DATA_DIR="$2"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      usage >&2
      exit 1
      ;;
  esac
done

if [[ "$SYSTEM" -eq 1 ]]; then
  INSTALL_DIR="/opt/polyterm"
  BIN_DIR="/usr/local/bin"
  DATA_DIR="/usr/local/share"
else
  INSTALL_DIR="$HOME/.local/opt/polyterm"
  BIN_DIR="$HOME/.local/bin"
  DATA_DIR="${XDG_DATA_HOME:-$HOME/.local/share}"
fi

[[ -n "$CUSTOM_INSTALL_DIR" ]] && INSTALL_DIR="$CUSTOM_INSTALL_DIR"
[[ -n "$CUSTOM_BIN_DIR" ]] && BIN_DIR="$CUSTOM_BIN_DIR"
[[ -n "$CUSTOM_DATA_DIR" ]] && DATA_DIR="$CUSTOM_DATA_DIR"

# Strip trailing slashes (except root "/") for predictable path comparisons.
strip_trailing_slash() {
  local p="$1"
  while [[ "$p" != "/" && "$p" == */ ]]; do
    p="${p%/}"
  done
  printf '%s' "$p"
}

# Convert a path (relative or absolute, existing or not) to an absolute path without resolving
# symlinks unless requested via canonical_path.
to_abs_path() {
  local p="$1"
  if [[ "$p" != /* ]]; then
    p="$PWD/$p"
  fi
  if command -v realpath >/dev/null 2>&1; then
    strip_trailing_slash "$(realpath -m -s "$p")"
  else
    strip_trailing_slash "$p"
  fi
}

# Resolve a path's canonical form (resolving symlinks on existing ancestors even when trailing
# components do not exist yet).
canonical_path() {
  local target="$1"
  if [[ "$target" != /* ]]; then
    target="$PWD/$target"
  fi
  if command -v realpath >/dev/null 2>&1; then
    strip_trailing_slash "$(realpath -m "$target")"
    return
  fi

  local suffix=""
  local cur="$target"
  while [[ ! -d "$cur" && "$cur" != "/" ]]; do
    suffix="/$(basename "$cur")$suffix"
    cur="$(dirname "$cur")"
  done
  local real_base
  real_base="$(cd "$cur" && pwd -P)"
  if [[ "$real_base" == "/" ]]; then
    strip_trailing_slash "/${suffix#/}"
  else
    strip_trailing_slash "${real_base}${suffix}"
  fi
}

INSTALL_DIR="$(to_abs_path "$INSTALL_DIR")"
BIN_DIR="$(to_abs_path "$BIN_DIR")"
DATA_DIR="$(to_abs_path "$DATA_DIR")"

APPS_DIR="$DATA_DIR/applications"
ICONS_DIR="$DATA_DIR/icons/hicolor"
DESKTOP_FILE="$APPS_DIR/polyterm.desktop"
ICON_SIZES=(16x16 32x32 48x48 64x64 128x128 256x256)

# Written into the install folder, so that an update can reuse the same folders (issue #693).
# See docs/packaging.md.
RECORD_NAME="install-record.txt"

# A directory is considered a PolyTerm installation only when all three bundled binaries exist.
is_polyterm_install_dir() {
  local dir="$1"
  [[ -f "$dir/PolyTerm" && -f "$dir/cli/polyterm" && -f "$dir/mcp/polyterm-mcp" ]]
}

# Populate MANIFEST_ENTRIES from $1/MANIFEST.txt (excluding MANIFEST.txt itself) and validate paths.
# When $2 == "require_present", fail if any listed file is missing on disk.
read_manifest() {
  local base_dir="$1"
  local mode="${2:-}"
  local manifest_file="$base_dir/MANIFEST.txt"
  MANIFEST_ENTRIES=()

  if [[ ! -f "$manifest_file" ]]; then
    echo "Error: manifest not found: $manifest_file" >&2
    exit 1
  fi

  local rel
  while IFS= read -r rel || [[ -n "$rel" ]]; do
    [[ -z "$rel" || "$rel" == "MANIFEST.txt" ]] && continue
    if [[ "$rel" == /* || "$rel" == ".." || "$rel" == "../"* || "$rel" == *"/.." || "$rel" == *"/../"* ]]; then
      echo "Error: unsafe path in $manifest_file: '$rel'" >&2
      exit 1
    fi
    if [[ "$mode" == "require_present" && ! -e "$base_dir/$rel" && ! -L "$base_dir/$rel" ]]; then
      echo "Error: packaged file listed in $manifest_file is missing: '$rel'" >&2
      exit 1
    fi
    MANIFEST_ENTRIES+=("$rel")
  done < "$manifest_file"

  if [[ "${#MANIFEST_ENTRIES[@]}" -eq 0 ]]; then
    echo "Error: $manifest_file is empty." >&2
    exit 1
  fi
}

# Record the folders used in $1/install-record.txt. It's also added to $1/MANIFEST.txt, so that an older
# install.sh, which doesn't know about it, still accepts the folder and still removes it on uninstall.
write_install_record() {
  local dir="$1"
  local manifest_file="$dir/MANIFEST.txt"
  local tmp
  tmp="$(mktemp "$dir/.install-record.XXXXXX")"
  {
    echo "# Written by install.sh. PolyTerm uses it to update with the same folders."
    printf 'format=1\n'
    printf 'system=%s\n' "$SYSTEM"
    printf 'install-dir=%s\n' "$INSTALL_DIR"
    printf 'bin-dir=%s\n' "$BIN_DIR"
    printf 'data-dir=%s\n' "$DATA_DIR"
  } > "$tmp"
  chmod 644 "$tmp"
  mv -fT "$tmp" "$dir/$RECORD_NAME"

  if ! grep -Fxq "$RECORD_NAME" "$manifest_file"; then
    # Don't join it to a last line that has no newline.
    [[ -z "$(tail -c 1 "$manifest_file")" ]] || echo >> "$manifest_file"
    printf '%s\n' "$RECORD_NAME" >> "$manifest_file"
  fi
}

# Return 0 if every file and symlink inside $1 is listed in $1/MANIFEST.txt (or is MANIFEST.txt or the
# install record, which a newer tarball's MANIFEST.txt doesn't list).
dir_has_only_manifest_files() {
  local dir="$1"
  [[ -f "$dir/MANIFEST.txt" ]] || return 1
  local extra
  extra="$(
    LC_ALL=C comm -23 \
      <(cd "$dir" && find . -mindepth 1 ! -path './MANIFEST.txt' ! -path "./$RECORD_NAME" \( -type f -o -type l \) -printf '%P\n' | LC_ALL=C sort -u) \
      <(sed '/^$/d; /^MANIFEST\.txt$/d' "$dir/MANIFEST.txt" | LC_ALL=C sort -u)
  )"
  [[ -z "$extra" ]]
}

# Remove only files listed in $1/MANIFEST.txt (plus MANIFEST.txt) and any manifest-owned ancestor
# directories that become empty, leaving unrelated files and directories untouched.
remove_manifest_files() {
  local dir="$1"
  read_manifest "$dir"

  local -A seen_dirs=()
  local rel parent
  for rel in "${MANIFEST_ENTRIES[@]}"; do
    rm -f "$dir/$rel"
    parent="$(dirname "$rel")"
    while [[ "$parent" != "." && "$parent" != "/" ]]; do
      seen_dirs["$parent"]=1
      parent="$(dirname "$parent")"
    done
  done
  rm -f "$dir/MANIFEST.txt" "$dir/$RECORD_NAME"

  if [[ "${#seen_dirs[@]}" -gt 0 ]]; then
    local sub
    while IFS= read -r sub; do
      [[ -n "$sub" ]] && rmdir "$dir/$sub" 2>/dev/null || true
    done < <(printf '%s\n' "${!seen_dirs[@]}" | LC_ALL=C sort -r)
  fi

  if rmdir "$dir" 2>/dev/null; then
    echo "Removed app directory: $dir"
  else
    echo "Removed PolyTerm files from $dir (kept directory because other files remain)."
  fi
}

check_safe_install_dir() {
  local resolved real_home
  resolved="$(canonical_path "$1")"
  real_home="$(canonical_path "$HOME")"
  case "$resolved" in
    ""|"/"|"$HOME"|"$real_home"|"$HOME/.local"|"$real_home/.local"|"$HOME/.local/opt"|"$real_home/.local/opt"|"/opt"|"/usr"|"/usr/local"|"/home"|"/root"|"/tmp"|"/var")
      echo "Error: refusing to operate on unsafe install directory '$1' (resolved: '$resolved')." >&2
      exit 1
      ;;
  esac
}

# Quote a single argument for a Desktop Entry Exec= key (Freedesktop Desktop Entry Specification).
# Literal '%' is doubled ('%%'). If the argument contains reserved characters, it is wrapped in
# double quotes with '\', '"', '$', and '`' escaped for both desktop string unescaping and Exec quoting.
quote_desktop_arg() {
  local raw="$1"
  local escaped="${raw//%/%%}"
  if [[ "$raw" =~ [[:space:]\"\'\\\>\<\~\|\&\;\$\*\?\#\(\)\`] ]]; then
    escaped="${escaped//\\/\\\\\\\\}"
    escaped="${escaped//\"/\\\\\"}"
    escaped="${escaped//\$/\\\\\$}"
    escaped="${escaped//\`/\\\\\`}"
    printf '"%s"' "$escaped"
  else
    printf '%s' "$escaped"
  fi
}

# Format the Exec= value for polyterm-gui. GLib's DesktopAppInfo rejects a literal '%' (escaped as
# '%%') in argv[0] when checking if the executable exists, so paths containing '%' are launched via
# /bin/sh while all other paths invoke polyterm-gui directly.
format_desktop_exec() {
  local raw="$1"
  if [[ "$raw" == *%* ]]; then
    printf '/bin/sh -c %s _ %s' "$(quote_desktop_arg 'exec "$1"')" "$(quote_desktop_arg "$raw")"
  else
    quote_desktop_arg "$raw"
  fi
}

refresh_desktop_caches() {
  if command -v update-desktop-database >/dev/null 2>&1 && [[ -d "$APPS_DIR" ]]; then
    update-desktop-database "$APPS_DIR" >/dev/null 2>&1 || true
  fi
  if command -v gtk-update-icon-cache >/dev/null 2>&1 && [[ -d "$ICONS_DIR" ]]; then
    gtk-update-icon-cache -q -f -t "$ICONS_DIR" >/dev/null 2>&1 || true
  fi
}

if [[ "$SYSTEM" -eq 1 && "$EUID" -ne 0 && -z "$CUSTOM_INSTALL_DIR" && -z "$CUSTOM_BIN_DIR" && -z "$CUSTOM_DATA_DIR" ]]; then
  if [[ "$UNINSTALL" -eq 1 ]]; then
    echo "Error: --system --uninstall requires root privileges (try: sudo $0 --system --uninstall)." >&2
  else
    echo "Error: --system requires root privileges (try: sudo $0 --system)." >&2
  fi
  exit 1
fi

check_safe_install_dir "$INSTALL_DIR"

if [[ "$UNINSTALL" -eq 0 && "$INSTALL_DIR$BIN_DIR$DATA_DIR" == *$'\n'* ]]; then
  echo "Error: folder names can't contain line breaks." >&2
  exit 1
fi

if [[ "$UNINSTALL" -eq 1 ]]; then
  # Validate INSTALL_DIR up front before removing any symlinks or desktop files.
  if [[ -e "$INSTALL_DIR" && ! -d "$INSTALL_DIR" ]]; then
    echo "Error: '$INSTALL_DIR' is not a directory; refusing to uninstall." >&2
    exit 1
  fi
  if [[ -d "$INSTALL_DIR" ]]; then
    if ! is_polyterm_install_dir "$INSTALL_DIR"; then
      echo "Error: '$INSTALL_DIR' does not look like a PolyTerm installation (expected PolyTerm, cli/polyterm, and mcp/polyterm-mcp); refusing to remove it." >&2
      exit 1
    fi
    if [[ -f "$INSTALL_DIR/MANIFEST.txt" ]]; then
      read_manifest "$INSTALL_DIR"
    fi
  fi

  echo "== Uninstalling PolyTerm =="
  REAL_INSTALL_DIR="$(canonical_path "$INSTALL_DIR")"
  REMOVED_ANY=0

  for name in polyterm polyterm-gui polyterm-mcp; do
    link_path="$BIN_DIR/$name"
    if [[ -L "$link_path" ]]; then
      target="$(readlink "$link_path")"
      if [[ "$target" == "$INSTALL_DIR/"* || "$target" == "$REAL_INSTALL_DIR/"* ]]; then
        rm -f "$link_path"
        echo "Removed symlink: $link_path"
        REMOVED_ANY=1
      else
        echo "Skipping $link_path (points to '$target', not inside '$INSTALL_DIR')."
      fi
    elif [[ -e "$link_path" ]]; then
      echo "Skipping $link_path (not a symlink)."
    fi
  done

  if [[ -f "$DESKTOP_FILE" ]]; then
    rm -f "$DESKTOP_FILE"
    echo "Removed desktop entry: $DESKTOP_FILE"
    REMOVED_ANY=1
  fi

  for size in "${ICON_SIZES[@]}"; do
    icon_file="$ICONS_DIR/$size/apps/polyterm.png"
    if [[ -f "$icon_file" ]]; then
      rm -f "$icon_file"
      echo "Removed icon: $icon_file"
      REMOVED_ANY=1
    fi
  done

  if [[ -d "$INSTALL_DIR" ]]; then
    if [[ -f "$INSTALL_DIR/MANIFEST.txt" ]]; then
      remove_manifest_files "$INSTALL_DIR"
    else
      rm -rf "$INSTALL_DIR"
      echo "Removed app directory: $INSTALL_DIR"
    fi
    REMOVED_ANY=1
  fi

  refresh_desktop_caches

  if [[ "$REMOVED_ANY" -eq 1 ]]; then
    echo "== PolyTerm uninstalled =="
  else
    echo "No PolyTerm installation found at $INSTALL_DIR."
  fi
  echo "User settings and profiles in ~/.config/PolyTerm were not touched."
  exit 0
fi

# --- Install ---

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"

for required in \
  "$SCRIPT_DIR/PolyTerm" \
  "$SCRIPT_DIR/cli/polyterm" \
  "$SCRIPT_DIR/mcp/polyterm-mcp" \
  "$SCRIPT_DIR/MANIFEST.txt" \
  "$SCRIPT_DIR/share/applications/polyterm.desktop" \
  "$SCRIPT_DIR/share/icons/hicolor/256x256/apps/polyterm.png"
do
  if [[ ! -f "$required" ]]; then
    echo "Error: expected file not found: $required" >&2
    echo "Run install.sh from an extracted Linux release tarball, or use packaging/linux/build-portable-tarball.sh --install." >&2
    exit 1
  fi
done

# Fail before modifying anything if a non-symlink file occupies any target symlink name.
for name in polyterm polyterm-gui polyterm-mcp; do
  link_path="$BIN_DIR/$name"
  if [[ -e "$link_path" && ! -L "$link_path" ]]; then
    echo "Error: $link_path already exists and is not a symlink; refusing to overwrite." >&2
    exit 1
  fi
done

REAL_INSTALL_DIR="$(canonical_path "$INSTALL_DIR")"

# Refuse to wipe an existing non-empty directory that is not already a PolyTerm installation.
if [[ "$SCRIPT_DIR" != "$REAL_INSTALL_DIR" && ( -e "$INSTALL_DIR" || -L "$INSTALL_DIR" ) ]]; then
  if [[ -L "$INSTALL_DIR" ]]; then
    echo "Error: '$INSTALL_DIR' is a symlink; refusing to overwrite it." >&2
    exit 1
  fi
  if [[ ! -d "$INSTALL_DIR" ]]; then
    echo "Error: '$INSTALL_DIR' already exists and is not a directory; refusing to overwrite." >&2
    exit 1
  fi
  if [[ -n "$(ls -A "$INSTALL_DIR")" ]]; then
    if ! is_polyterm_install_dir "$INSTALL_DIR"; then
      echo "Error: '$INSTALL_DIR' is not empty and does not look like an existing PolyTerm installation; refusing to overwrite it." >&2
      exit 1
    fi
    if [[ -f "$INSTALL_DIR/MANIFEST.txt" ]] && ! dir_has_only_manifest_files "$INSTALL_DIR"; then
      echo "Error: '$INSTALL_DIR' contains files outside MANIFEST.txt; uninstall first or choose a dedicated --install-dir." >&2
      exit 1
    fi
  fi
fi

if [[ "$SCRIPT_DIR" == "$REAL_INSTALL_DIR" && "$SYSTEM" -eq 1 ]] && ! dir_has_only_manifest_files "$INSTALL_DIR"; then
  echo "Error: refusing --system in-place install on '$INSTALL_DIR' because it contains files outside MANIFEST.txt; install to a dedicated directory or remove the extra files first." >&2
  exit 1
fi

echo "== Installing PolyTerm to $INSTALL_DIR =="

mkdir -p "$(dirname "$INSTALL_DIR")"
REAL_INSTALL_DIR="$(canonical_path "$INSTALL_DIR")"

if [[ "$SCRIPT_DIR" == "$REAL_INSTALL_DIR" ]]; then
  echo "Files are already in $INSTALL_DIR; refreshing symlinks and desktop integration."
  write_install_record "$INSTALL_DIR"
  if [[ "$SYSTEM" -eq 1 ]]; then
    chmod 755 "$INSTALL_DIR"
    chmod -R u+rwX,go+rX,go-w "$INSTALL_DIR"
    if [[ "$EUID" -eq 0 ]]; then
      chown -R root:root "$INSTALL_DIR"
    fi
  fi
else
  STAGE_TMP="$(mktemp -d "$(dirname "$INSTALL_DIR")/.polyterm-install.XXXXXX")"
  OLD_TMP=""
  OLD_MOVED=0
  # Runs on any failure or signal before the new version is in place. Puts the old version back if it was
  # moved aside.
  cleanup_tmp() {
    if [[ -n "$OLD_TMP" && -d "$OLD_TMP/polyterm" ]]; then
      # With the old version safely aside, anything at INSTALL_DIR is an incomplete copy of the new one.
      [[ "$OLD_MOVED" -eq 1 ]] && rm -rf "$INSTALL_DIR"
      if [[ ! -e "$INSTALL_DIR" ]] && mv -T "$OLD_TMP/polyterm" "$INSTALL_DIR"; then
        echo "The install failed. The previous version is back in $INSTALL_DIR." >&2
      else
        echo "The install failed, and the previous version couldn't be put back. It's in $OLD_TMP/polyterm." >&2
      fi
    fi
    # Only ever removes an empty folder, so an old version that couldn't be put back stays.
    [[ -z "$OLD_TMP" ]] || rmdir "$OLD_TMP" 2>/dev/null || true
    if [[ -n "${STAGE_TMP:-}" && -d "$STAGE_TMP" ]]; then
      rm -rf "$STAGE_TMP"
    fi
  }
  trap cleanup_tmp EXIT

  # Copy only the files listed in MANIFEST.txt (plus MANIFEST.txt itself) so extracting the
  # flat tarball into a shared folder like ~/Downloads never pulls unrelated files into the
  # install directory (or exposes private files under --system).
  read_manifest "$SCRIPT_DIR" require_present
  (cd "$SCRIPT_DIR" && cp -a --parents -- "${MANIFEST_ENTRIES[@]}" "MANIFEST.txt" "$STAGE_TMP/")
  write_install_record "$STAGE_TMP"
  # mktemp creates directories with mode 0700; make the installed directory traversable (and
  # root-owned, world-readable for --system installs so non-root users can launch but not modify it).
  chmod 755 "$STAGE_TMP"
  if [[ "$SYSTEM" -eq 1 ]]; then
    chmod -R u+rwX,go+rX,go-w "$STAGE_TMP"
    if [[ "$EUID" -eq 0 ]]; then
      chown -R root:root "$STAGE_TMP"
    fi
  fi
  # Move the old version aside instead of deleting it first, so a failure never leaves no PolyTerm.
  if [[ -d "$INSTALL_DIR" ]]; then
    OLD_TMP="$(mktemp -d "$(dirname "$INSTALL_DIR")/.polyterm-old.XXXXXX")"
    mv -T "$INSTALL_DIR" "$OLD_TMP/polyterm"
    OLD_MOVED=1
  fi
  mv -T "$STAGE_TMP" "$INSTALL_DIR"
  STAGE_TMP=""
  trap - EXIT
  if [[ -n "$OLD_TMP" ]] && ! rm -rf "$OLD_TMP"; then
    echo "Note: couldn't remove all of the previous version. You can delete $OLD_TMP." >&2
  fi
fi

chmod +x \
  "$INSTALL_DIR/PolyTerm" \
  "$INSTALL_DIR/cli/polyterm" \
  "$INSTALL_DIR/mcp/polyterm-mcp" \
  "$INSTALL_DIR/install.sh"

mkdir -p "$BIN_DIR"
ln -sfn "$INSTALL_DIR/cli/polyterm" "$BIN_DIR/polyterm"
ln -sfn "$INSTALL_DIR/PolyTerm" "$BIN_DIR/polyterm-gui"
ln -sfn "$INSTALL_DIR/mcp/polyterm-mcp" "$BIN_DIR/polyterm-mcp"

echo "Linked binaries in $BIN_DIR:"
echo "  polyterm     -> $INSTALL_DIR/cli/polyterm"
echo "  polyterm-gui -> $INSTALL_DIR/PolyTerm"
echo "  polyterm-mcp -> $INSTALL_DIR/mcp/polyterm-mcp"

# Write desktop entry with the resolved polyterm-gui path so desktop launchers work even when
# ~/.local/bin is not in the display manager's PATH.
mkdir -p "$APPS_DIR"
EXEC_CMD="$(format_desktop_exec "$BIN_DIR/polyterm-gui")"

DESKTOP_TMP="$(mktemp "$APPS_DIR/.polyterm.desktop.XXXXXX")"
while IFS= read -r line || [[ -n "$line" ]]; do
  if [[ "$line" == Exec=* ]]; then
    printf 'Exec=%s\n' "$EXEC_CMD"
  else
    printf '%s\n' "$line"
  fi
done < "$INSTALL_DIR/share/applications/polyterm.desktop" > "$DESKTOP_TMP"
chmod 644 "$DESKTOP_TMP"
mv "$DESKTOP_TMP" "$DESKTOP_FILE"
echo "Installed desktop entry: $DESKTOP_FILE"

for size in "${ICON_SIZES[@]}"; do
  src_icon="$INSTALL_DIR/share/icons/hicolor/$size/apps/polyterm.png"
  if [[ -f "$src_icon" ]]; then
    mkdir -p "$ICONS_DIR/$size/apps"
    cp "$src_icon" "$ICONS_DIR/$size/apps/polyterm.png"
    chmod 644 "$ICONS_DIR/$size/apps/polyterm.png"
  fi
done
echo "Installed hicolor icons under: $ICONS_DIR"

refresh_desktop_caches

echo "== PolyTerm installed =="
if [[ ":$PATH:" != *":$BIN_DIR:"* ]]; then
  echo "Note: $BIN_DIR is not in your current PATH."
  echo "Add it to your shell profile to run polyterm from the terminal, e.g.:"
  echo "  export PATH=\"$BIN_DIR:\$PATH\""
fi

UNINSTALL_CMD="$(printf '%q' "$INSTALL_DIR/install.sh") --uninstall"
if [[ "$SYSTEM" -eq 1 ]]; then
  UNINSTALL_CMD="sudo $(printf '%q' "$INSTALL_DIR/install.sh") --system --uninstall"
fi
[[ -n "$CUSTOM_INSTALL_DIR" ]] && UNINSTALL_CMD+=" --install-dir $(printf '%q' "$INSTALL_DIR")"
[[ -n "$CUSTOM_BIN_DIR" ]] && UNINSTALL_CMD+=" --bin-dir $(printf '%q' "$BIN_DIR")"
[[ -n "$CUSTOM_DATA_DIR" ]] && UNINSTALL_CMD+=" --data-dir $(printf '%q' "$DATA_DIR")"
echo "To uninstall later, run: $UNINSTALL_CMD"
