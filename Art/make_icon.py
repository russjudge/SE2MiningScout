"""Writes the block icon the way the game stores its own: 200x200 sRGB, premultiplied alpha, 8 mips, in a DDS
container (the stock icons are DDS data in a .png file). Usage: make_icon.py <raw rgba pixels> <output>"""
import struct, sys

SIZE, MIPS, SRGB8 = 200, 8, 0x1D
raw, out = sys.argv[1], sys.argv[2]
src = open(raw, "rb").read()
assert len(src) == SIZE * SIZE * 4
level = [[src[i + c] * src[i + 3] / 255 for c in range(3)] + [src[i + 3]] for i in range(0, len(src), 4)]
header = struct.pack("<4s7I", b"DDS ", 124, 0x2100F, SIZE, SIZE, SIZE * 4, 1, MIPS) + bytes(44)
header += struct.pack("<2I4s5I", 32, 4, b"DX10", 0, 0, 0, 0, 0) + struct.pack("<5I", 0x401008, 0, 0, 0, 0)
header += struct.pack("<5I", SRGB8, 3, 0, 1, 0)
assert len(header) == 148
data, size = bytearray(header), SIZE
for _ in range(MIPS):
    for p in level:
        data += bytes(min(255, round(v)) for v in p)
    half = max(1, size // 2)
    step = size / half
    nxt = []
    for y in range(half):
        ys = range(int(y * step), max(int(y * step) + 1, int((y + 1) * step)))
        for x in range(half):
            xs = range(int(x * step), max(int(x * step) + 1, int((x + 1) * step)))
            cells = [level[j * size + i] for j in ys for i in xs]
            nxt.append([sum(c[k] for c in cells) / len(cells) for k in range(4)])
    level, size = nxt, half
open(out, "wb").write(data)
print(len(data), "bytes")
