"""Run without arguments to regenerate fixtures, or pass the GIF test export directory."""
from pathlib import Path
import struct
import sys
from PIL import Image, ImageSequence

root = Path(__file__).parent
palette = bytes.fromhex("000000 ff0000 00ff00 0000ff")


def frame(x, y, w, h, method, local=False, interlace=False):
    data = struct.pack("<BBBBHBB", 33, 249, 4, method * 4 + 1, method + 2, 0, 0)
    data += struct.pack("<B4HB", 44, x, y, w, h, 129 * local + 64 * interlace)
    if local:
        data += bytes.fromhex("000000 ffff00 00ffff ff00ff")
    rows = list(range(h))
    if interlace:
        rows = rows[::8] + rows[4::8] + rows[2::4] + rows[1::2]
    bits = 0
    count = 0
    for j in rows:
        for i in range(w):
            bits |= (4 + ((i + j + method) % 4) * 8) << count
            count += 6
    bits |= 5 << count
    packed = bits.to_bytes((count + 10) // 8, "little")
    return data + bytes([2, len(packed)]) + packed + b"\0"


def generate():
    # Keep sending literals past the last dictionary slot, then reset.
    literals = [256] + [i % 256 for i in range(4096)] + [256, 42, 257]
    packed = bytearray()
    bits = count = 0
    for i, value in enumerate(literals):
        size = 9 if i > 4097 else min(12, (max(0, i - 1) + 257).bit_length())
        bits |= value << count
        count += size
        while count >= 8:
            packed.append(bits & 255)
            bits >>= 8
            count -= 8
    if count:
        packed.append(bits)
    dimensions = struct.pack("<HH", 4097, 1)
    data = b"GIF89a" + dimensions + bytes([135, 0, 0])
    data += b"".join(bytes([v]) * 3 for v in range(256))
    data += b"," + bytes(4) + dimensions + bytes([0, 8])
    for i in range(0, len(packed), 255):
        chunk = packed[i:i + 255]
        data += bytes([len(chunk)]) + chunk
    (root / "late.gif").write_bytes(data + b"\0;")
    with Image.open(root / "late.gif") as im:
        assert im.convert("L").tobytes() == bytes(range(256)) * 16 + bytes([42])

    data = b"GIF89a" + struct.pack("<HHBBB", 9, 11, 129, 0, 0) + palette
    data += b"!\xff\x0bNETSCAPE2.0\x03\x01\x07\0\0"
    data += frame(0, 0, 9, 11, 0, interlace=True)
    data += frame(1, 1, 6, 8, 3, local=True)
    data += frame(2, 3, 5, 6, 2)
    data += frame(4, 4, 3, 3, 1, local=True) + b";"
    (root / "passes.gif").write_bytes(data)
    with Image.open(root / "passes.gif") as im:
        expected = b"".join(f.convert("RGBA").tobytes() for f in ImageSequence.Iterator(im))
    (root / "passes.rgba").write_bytes(expected)


def check(folder):
    for name in ("exact", "gradient", "dither", "motion"):
        with Image.open(folder / (name + ".gif")) as im:
            assert im.info["loop"] == 7
            for i, frame_image in enumerate(ImageSequence.Iterator(im)):
                assert frame_image.info["duration"] == 30 + i * 10
                pixels = frame_image.convert("RGBA").tobytes()
                original = (folder / f"{name}{i}.rgba").read_bytes()
                assert pixels[3::4] == original[3::4]
                errors = [abs(a - b) for j, (a, b) in enumerate(zip(pixels, original))
                          if j % 4 != 3 and original[j | 3]]
                print(name, i, "max", max(errors), "MAE", sum(errors) / len(errors))
                if name in ("exact", "motion"):
                    assert max(errors) == 0
            assert im.n_frames == (4 if name == "motion" else 1)


if __name__ == "__main__":
    if len(sys.argv) == 1:
        generate()
    else:
        check(Path(sys.argv[1]))
