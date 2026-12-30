"""Generate an optional larger sample for independent comparisons."""
import io
from pathlib import Path
import random
import struct
import subprocess
from PIL import Image


def make(index):
    rng = random.Random(index)
    width = rng.randrange(1, 150)
    height = rng.randrange(1, 150)
    alpha = index % 4 >= 2
    mode = "RGBA" if alpha else "RGB"
    image = Image.new(mode, (width, height))
    palette = [tuple(rng.randrange(1, 256) for _ in mode)
               for _ in range(1 + index % 16)]
    if index % 5 == 0:
        image.putdata(rng.choices(palette, k=width * height))
    elif index % 5 == 1:
        image.frombytes(rng.randbytes(width * height * len(mode)))
    else:
        for y in range(height):
            for x in range(width):
                image.putpixel((x, y), ((x * index) % 256, (x ^ y) % 256,
                                        (x*y + index) % 256,
                                        (x + y * index) % 255 + 1 if alpha else 255))
    encoded = io.BytesIO()
    lossless = index % 2 == 0
    image.save(encoded, "WEBP", lossless=lossless, method=index % 7,
               quality=index % 101, exact=True)
    data = encoded.getvalue()
    if lossless:
        expected = b"".join(c.tobytes() for c in image.split())
    else:
        expected = subprocess.run(
            ["ffmpeg", "-v", "error", "-threads", "1", "-i", "pipe:0",
             "-threads", "1", "-f", "rawvideo", "-pix_fmt",
             "yuva420p" if alpha else "yuv420p", "pipe:1"],
            input=data, capture_output=True, check=True, timeout=4).stdout
    return struct.pack("<II", len(data), len(expected)) + data + expected


Path(__file__).with_name("overlap.bin").write_bytes(make(242))
with Path(__file__).with_name("extra.bin").open("wb") as file:
    for index in range(320):
        file.write(make(index))
