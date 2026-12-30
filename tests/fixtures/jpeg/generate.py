from pathlib import Path
from subprocess import check_output
from io import BytesIO
from PIL import Image

root = Path(__file__).parent

# MCU-aligned edges isolate sample placement from compression artefacts.
square = Image.new("YCbCr", (101, 85), (64, 64, 64))
square.paste((192, 192, 192), (48, 32, 80, 64))
square.save(root / "alignment.jpg", quality=100, subsampling=2)


def picture(w, h):
    image = Image.new("RGB", (w, h))
    image.putdata([((x * 17 + y * 5 + 60) % 256, (x * y + 100) % 256,
                    (x * 3 + y * 19) % 256) for y in range(h) for x in range(w)])
    return image


for name, sampling, progressive in [
        ("444", 0, False), ("422", 1, True), ("420", 2, False),
        ("440", 1, False), ("progressive", 2, True)]:
    path = root / (name + ".jpg")
    image = picture(33, 17) if name == "440" else picture(17, 33)
    image.save(path, quality=91, optimize=True, progressive=progressive,
               subsampling=sampling, restart_marker_blocks=2)
    if name == "440":
        # Swapping the frame axes and factors preserves the MCU count and block order.
        data = bytearray(path.read_bytes())
        pos = data.index(b"\xff\xc0")
        data[pos+5:pos+9] = bytes([0, 33, 0, 17])
        data[pos+11] = 0x12
        path.write_bytes(data)
    path.with_suffix(".bin").write_bytes(check_output([
        "ffmpeg", "-v", "error", "-i", str(path), "-f", "rawvideo", "-"]))


for w, h in [(1, 1), (7, 9), (33, 41)]:
    path = root / f"gray{w}.jpg"
    picture(w, h).convert("L").save(path, optimize=True, progressive=w == 33)
    path.with_suffix(".bin").write_bytes(Image.open(path).tobytes())


picture(17, 33).save(root / "rgb.jpg", keep_rgb=True, quality=90)

# Separate scans let each reference plane use the same reduced transform without chroma expansion.
parts = []
expected = [bytearray() for _ in range(4)]
for i, band in enumerate(picture(40, 32).convert("YCbCr").split()):
    stream = BytesIO()
    band.save(stream, "JPEG", quality=89, optimize=True, restart_marker_blocks=3)
    data = stream.getvalue()
    for level, output in enumerate(expected):
        decoded = Image.open(BytesIO(data))
        decoded.draft("L", (40 >> level, 32 >> level))
        assert decoded.size == (40 >> level, 32 >> level)
        output.extend(decoded.tobytes())
    frame = data.index(b"\xff\xc0")
    scan = data.index(b"\xff\xda")
    if i == 0:
        parts.append(data[:frame] + b"\xff\xc1\x00\x11" + data[frame+4:frame+9]
                     + bytes([3, 1, 17, 0, 2, 17, 0, 3, 17, 0]))
    parts.append(data[frame+13:scan+5] + bytes([i+1]) + data[scan+6:-2])

(root / "separate.jpg").write_bytes(b"".join(parts) + b"\xff\xd9")
for level, output in enumerate(expected):
    (root / f"separate{level}.bin").write_bytes(output)

# A 4:3 ratio distinguishes exact component extents from integer subsampling.
def segment(marker, payload):
    return bytes([255, marker]) + (2 + len(payload)).to_bytes(2, "big") + payload


constant = bytes([1]) + bytes(16)
(root / "fractional.jpg").write_bytes(
    b"\xff\xd8" + segment(219, bytes([0]) + bytes([1]) * 64)
    + segment(192, bytes([8, 0, 13, 0, 29, 3, 1, 65, 0, 2, 49, 0, 3, 17, 0]))
    + segment(196, bytes([0]) + constant + bytes([16]) + constant)
    + segment(218, bytes([3, 1, 0, 2, 0, 3, 0, 0, 63, 0])) + bytes(4) + b"\xff\xd9")


def empty_bands(side):
    dimension = side.to_bytes(2, "big")
    blocks = (side // 8) ** 2
    result = bytearray(b"\xff\xd8")
    result += segment(219, bytes([0]) + bytes([1]) * 64)
    result += segment(194, bytes([8]) + dimension * 2 + bytes([1, 1, 17, 0]))
    result += segment(196, bytes([0]) + constant + bytes([16, 1]) + bytes(15) + bytes([224]))
    result += segment(218, bytes([1, 1, 0, 0, 0, 0])) + bytes(blocks // 8)
    if blocks % 8:
        result.append((1 << (8 - blocks % 8)) - 1)

    # Each run needs one code bit and fourteen extension bits, even for the final band.
    bits = ""
    while blocks:
        count = min(blocks, 32767)
        assert count >= 16384
        bits += "0" + format(count - 16384, "014b")
        blocks -= count
    bits += "1" * (-len(bits) % 8)
    runs = int(bits, 2).to_bytes(len(bits) // 8, "big").replace(b"\xff", b"\xff\x00")
    for start in range(1, 64, 2):
        for approximation in [3, 0x32, 0x21, 0x10]:
            result += segment(218, bytes([1, 1, 0, start, min(start + 1, 63), approximation]))
            result += runs
    return result + b"\xff\xd9"


(root / "empty-bands.jpg").write_bytes(empty_bands(1024))


for name, sampling in [("progressive444", 0), ("progressive440", 1)]:
    path = root / (name + ".jpg")
    picture(65, 65).save(path, quality=91, progressive=True,
                         subsampling=sampling, restart_marker_blocks=3)
    if name == "progressive440":
        data = bytearray(path.read_bytes())
        data[data.index(b"\xff\xc2") + 11] = 0x12
        path.write_bytes(data)


# The first AC amplitude is -4 shifted by 13. A one correction exceeds Int16.
(root / "correction-limit.jpg").write_bytes(
    b"\xff\xd8" + segment(219, bytes([0]) + bytes([1]) * 64)
    + segment(194, bytes([8, 0, 8, 0, 8, 1, 1, 17, 0]))
    + segment(196, bytes([0]) + constant + bytes([16, 1, 1]) + bytes(14) + bytes([3, 0]))
    + segment(218, bytes([1, 1, 0, 0, 0, 0])) + b"\x7f"
    + segment(218, bytes([1, 1, 0, 10, 10, 13])) + b"\x3f"
    + segment(218, bytes([1, 1, 0, 10, 10, 0xdc])) + b"\x9f\xff\xd9")
