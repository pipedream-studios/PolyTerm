#!/usr/bin/env python3
"""Extract PNG icons from a Windows .ico file into a hicolor icon directory tree.

PolyTerm's canonical app icon is src/PolyTerm.App/Assets/app.ico, whose embedded
entries are already PNG images (16x16 through 256x256). Extracting them at
packaging time keeps app.ico as the single source of truth without needing
ImageMagick or Pillow on build hosts or CI runners.

Usage:
    extract-ico-pngs.py <input.ico> <hicolor-output-dir> [icon-name]
"""

import os
import struct
import sys

PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


def main() -> int:
    if len(sys.argv) < 3 or len(sys.argv) > 4:
        print(
            f"Usage: {sys.argv[0]} <input.ico> <hicolor-output-dir> [icon-name]",
            file=sys.stderr,
        )
        return 1

    ico_path = sys.argv[1]
    out_dir = sys.argv[2]
    icon_name = sys.argv[3] if len(sys.argv) == 4 else "polyterm"

    with open(ico_path, "rb") as f:
        data = f.read()

    if len(data) < 6:
        print(f"Error: {ico_path} is too small to be a valid ICO file.", file=sys.stderr)
        return 1

    reserved, ico_type, count = struct.unpack_from("<HHH", data, 0)
    if reserved != 0 or ico_type != 1 or count == 0:
        print(
            f"Error: {ico_path} does not have a valid ICO header "
            f"(reserved={reserved}, type={ico_type}, count={count}).",
            file=sys.stderr,
        )
        return 1

    extracted = []
    for index in range(count):
        entry_offset = 6 + index * 16
        if entry_offset + 16 > len(data):
            print(f"Error: {ico_path} is truncated at directory entry {index}.", file=sys.stderr)
            return 1

        width, height, _colors, _reserved, _planes, _bpp, size, offset = struct.unpack_from(
            "<BBBBHHII", data, entry_offset
        )
        width = 256 if width == 0 else width
        height = 256 if height == 0 else height

        if offset + size > len(data):
            print(
                f"Error: {ico_path} image {index} ({width}x{height}) extends past EOF.",
                file=sys.stderr,
            )
            return 1

        payload = data[offset : offset + size]
        if not payload.startswith(PNG_SIGNATURE):
            print(
                f"Error: {ico_path} image {index} ({width}x{height}) is not a PNG entry.",
                file=sys.stderr,
            )
            return 1

        if width != height:
            print(
                f"Error: {ico_path} image {index} ({width}x{height}) is not square.",
                file=sys.stderr,
            )
            return 1

        target_dir = os.path.join(out_dir, f"{width}x{height}", "apps")
        os.makedirs(target_dir, exist_ok=True)
        target_path = os.path.join(target_dir, f"{icon_name}.png")
        with open(target_path, "wb") as out:
            out.write(payload)
        extracted.append(f"{width}x{height}")

    if "256x256" not in extracted:
        print(f"Error: {ico_path} did not contain a 256x256 PNG entry.", file=sys.stderr)
        return 1

    print(f"Extracted {len(extracted)} PNG icons from {ico_path}: {', '.join(extracted)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
