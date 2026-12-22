"""Mega Man X4/X5/X6 PS1 player-sprite LZSS decompressor.

Algorithm reconstructed from Gemini's C version of Capcom's original routine
(romhacking.net topic 21330).  Words are 16-bit little endian.

Usage:
    python x6_decompress.py input.bin output.bin [mode]
mode = 0 : reload flags when bit15 set (verbatim C transcription)
       1 : reload flags every 16 consumed flag bits (corrected)
"""
import struct
import sys


def decompress(data: bytes, mode: int = 1):
    if len(data) % 2:
        data = data[:-1]
    words = struct.unpack("<%dH" % (len(data) // 2), data)
    out = []
    flag = 0x8000
    i = 0
    remaining = 0          # only used by mode 1
    n = len(words)
    while i < n:
        if mode == 0:
            if flag & 0x8000:
                flag = (words[i] << 16) | 1
                i += 1
        else:
            if remaining == 0:
                flag = (words[i] << 16) | 1
                i += 1
                remaining = 16

        if flag & 0x80000000:
            jmp = words[i]
            i += 1
            if jmp & 0xF800:
                ln = jmp >> 11
                jmp &= 0x7FF
            else:
                ln = words[i]
                i += 1
            if (jmp | ln) == 0:
                break
            if jmp == 0:
                out.extend([0] * ln)
            else:
                if jmp > len(out):
                    raise ValueError("bad backref jmp=%d at out=%d" % (jmp, len(out)))
                start = len(out) - jmp
                for k in range(ln):
                    out.append(out[start + k])
        else:
            out.append(words[i])
            i += 1

        flag = (flag << 1) & 0xFFFFFFFF
        if mode == 1:
            remaining -= 1

    return struct.pack("<%dH" % len(out), *out)


if __name__ == "__main__":
    src, dst = sys.argv[1], sys.argv[2]
    mode = int(sys.argv[3]) if len(sys.argv) > 3 else 1
    raw = open(src, "rb").read()
    dec = decompress(raw, mode)
    open(dst, "wb").write(dec)
    print("in=%d out=%d mode=%d" % (len(raw), len(dec), mode))
