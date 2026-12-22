"""Exact port of Capcom's Mega Man X4/X5/X6 PSX LZSS decompressor.

MIPS routine at 0x80016FF4 (documented by DarkSamus993/Gemini):
  entry: t1 = *in++            (16 flag bits)
         t0 = 0x8000           (current bit)
         a3 = 16               (tokens per flag word)
  loop:  if (t0 & t1): match else literal
         t0 >>= 1; a3--
         if a3 == 0: restart at entry (new flag word)
  match: jmp = *in++
         if (jmp & 0xF800): len = jmp >> 11; jmp &= 0x7FF
         else:              len = *in++
         if (jmp | len) == 0: return
         if jmp == 0: emit len zero words
         else: copy len words from out[-jmp]
"""
import struct


class DecompressEnded(Exception):
    pass


def decompress(data: bytes, offset: int = 0, max_words: int = 4 * 1024 * 1024,
               stop_on_end: bool = True):
    if len(data) % 2:
        data = data[:-1]
    words = struct.unpack("<%dH" % (len(data) // 2), data)
    i = offset // 2
    out = []
    n = len(words)

    while i < n:
        flags = words[i]
        i += 1
        bit = 0x8000
        for _ in range(16):
            if i >= n:
                return struct.pack("<%dH" % len(out), *out)
            if flags & bit:
                jmp = words[i]
                i += 1
                if jmp & 0xF800:
                    ln = jmp >> 11
                    jmp &= 0x7FF
                else:
                    if i >= n:
                        return struct.pack("<%dH" % len(out), *out)
                    ln = words[i]
                    i += 1
                if (jmp | ln) == 0:
                    if stop_on_end:
                        return struct.pack("<%dH" % len(out), *out)
                    raise DecompressEnded()
                if jmp == 0:
                    out.extend([0] * ln)
                else:
                    if jmp > len(out):
                        raise ValueError("bad backref jmp=%d out=%d" % (jmp, len(out)))
                    start = len(out) - jmp
                    for k in range(ln):
                        out.append(out[start + k])
            else:
                out.append(words[i])
                i += 1

            if len(out) > max_words:
                raise ValueError("output exceeds cap")
            bit >>= 1

    return struct.pack("<%dH" % len(out), *out)
