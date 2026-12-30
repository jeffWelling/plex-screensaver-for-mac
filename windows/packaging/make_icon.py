#!/usr/bin/env python3
"""Writes Montage.ico beside this script: a 3x3 montage of flat tiles on black."""

import struct
import zlib
from pathlib import Path

SIZES = (16, 20, 24, 32, 48, 64, 128, 256)
TILES = (
    (232, 93, 74), (244, 169, 62), (242, 209, 80),
    (78, 168, 122), (58, 152, 168), (74, 120, 200),
    (128, 96, 184), (196, 88, 148), (214, 214, 206),
)


def chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))


def png(size):
    margin = max(1, round(size / 16))
    gap = max(1, round(size / 32))
    tile = (size - 2 * margin - 2 * gap) // 3
    start = (size - 3 * tile - 2 * gap) // 2

    def index(position):
        offset = position - start
        cell, within = divmod(offset, tile + gap)
        return cell if 0 <= cell < 3 and within < tile else None

    rows = bytearray()
    for y in range(size):
        rows.append(0)  # no filter
        row = index(y)
        for x in range(size):
            column = index(x)
            color = (0, 0, 0) if row is None or column is None else TILES[row * 3 + column]
            rows += bytes((*color, 255))
    header = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
            + chunk(b"IDAT", zlib.compress(bytes(rows), 9)) + chunk(b"IEND", b""))


def icon():
    images = [png(size) for size in SIZES]
    offset = 6 + 16 * len(images)
    directory = bytearray(struct.pack("<HHH", 0, 1, len(images)))
    for size, image in zip(SIZES, images):
        dimension = size % 256  # 0 means 256
        directory += struct.pack("<BBBBHHII", dimension, dimension, 0, 0, 1, 32, len(image), offset)
        offset += len(image)
    return bytes(directory) + b"".join(images)


if __name__ == "__main__":
    Path(__file__).with_name("Montage.ico").write_bytes(icon())
