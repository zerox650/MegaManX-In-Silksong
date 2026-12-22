#!/usr/bin/env python3
"""Extract Capcom MT Framework ARC v7 (Mega Man X Legacy Collection) archives.

Layout: header 'ARC\\0' + u16 version(7) + u16 entryCount,
then entryCount * 0x50 entries: char name[0x40], u32 hash, u32 packedSize,
u32 flags (low24 = unpackedSize, high8 = compression flag), u32 dataOffset.
Data blocks are raw zlib streams when flag != 0.
"""
import argparse, struct, zlib
from pathlib import Path


def extract(arc_path: Path, out_dir: Path):
    b = arc_path.read_bytes()
    if b[:4] != b'ARC\0':
        raise ValueError(f"Not ARC: {arc_path}")
    ver, cnt = struct.unpack_from('<HH', b, 4)
    if ver != 7:
        print(f"  [warn] version={ver}, expected 7; trying v7 layout anyway")

    out_dir.mkdir(parents=True, exist_ok=True)
    ok = 0
    for i in range(cnt):
        e = b[8 + i * 0x50: 8 + (i + 1) * 0x50]
        name = e[:0x40].split(b'\0')[0].decode('ascii', errors='replace')
        h, packed, flags, off = struct.unpack_from('<IIII', e, 0x40)
        unpacked = flags & 0x00ffffff
        compressed = (flags >> 24) != 0
        if off == 0 or packed == 0 or off + packed > len(b):
            continue
        chunk = b[off:off + packed]
        try:
            data = zlib.decompress(chunk) if compressed else chunk
        except zlib.error as err:
            print(f"  [{i}] zlib FAIL {name}: {err}")
            continue
        safe = name.replace('\\', '/').replace(':', '_')
        dest = out_dir / safe
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(data)
        ok += 1
    print(f"{arc_path.name}: {ok}/{cnt} entries -> {out_dir}")
    return ok


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--src', required=True, help='directory with .arc files')
    ap.add_argument('--out', required=True)
    ap.add_argument('--only', nargs='*', help='only these filenames')
    a = ap.parse_args()
    src, out = Path(a.src), Path(a.out)
    files = []
    if a.only:
        files = [src / n for n in a.only]
    else:
        files = sorted(src.glob('*.arc'))
    total = 0
    for f in files:
        if not f.exists():
            print('MISSING', f)
            continue
        total += extract(f, out / f.stem)
    print(f'TOTAL {total} files')


if __name__ == '__main__':
    main()
