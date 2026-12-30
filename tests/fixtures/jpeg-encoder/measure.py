import os
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np
from PIL import Image

probe = Path("artifacts/bin/Probe/release/ImageFormatter.Benchmarks.dll").resolve()
metric, source, start, stop = sys.argv[1:]
photos = sorted(Path(source).resolve().glob("*.jpg"))
qualities = [60, 75, 85, 95]


def score(path):
    Image.open(path).convert("RGB").save("decoded.png", compress_level=1)
    return float(subprocess.check_output([metric, "original.png", "decoded.png"]).split()[0])


def compare(path, divisor):
    fmt = ["gray", "yuvj444p", "yuvj420p"][divisor]
    data = subprocess.check_output(["ffmpeg", "-v", "error", "-threads", "1",
                                    "-i", path, "-threads", "1", "-pix_fmt", fmt,
                                    "-f", "rawvideo", "-"])
    ours = np.fromfile(path.with_suffix(".decoded"), dtype=np.uint8)
    return np.abs(ours.astype(int) - np.frombuffer(data, dtype=np.uint8)).max()


def run(i, image, divisor):
    width, height = image.size
    with open("input.raw", "wb") as stream:
        for j, plane in enumerate(image.convert("YCbCr" if divisor else "L").split()):
            if j and divisor == 2:
                plane = plane.reduce(2)
            stream.write(plane.tobytes())
    settings = qualities if i >= 0 else [0, 83, 100]
    Path("batch").write_text(f"input {width} {height} {divisor} " + " ".join(map(str, settings)))
    subprocess.run(["dotnet", probe, "batch"], check=True)
    reference = {}
    image.save("original.png", compress_level=1)

    def point(q):
        if q not in reference:
            image.save("ref.jpg", quality=q)
            reference[q] = score("ref.jpg"), os.path.getsize("ref.jpg")
        return reference[q]

    for effort in ("Fast", "Thorough"):
        for q in settings:
            path = Path(f"input-{effort}-{q}.jpg")
            error = compare(path, divisor)
            if error > 1:
                raise ValueError(f"{path} differs by {error} sample levels")
            if i < 0:
                print(width, height, divisor, effort, q, error, flush=True)
                continue
            target = score(path)
            lo, hi = 1, 100
            while hi - lo > 1:
                mid = (hi + lo) // 2
                if point(mid)[0] < target:
                    lo = mid
                else:
                    hi = mid
            a, b = point(lo)
            c, d = point(hi)
            equal = b + (d - b) * (target - a) / (c - a) if a <= target <= c and a < c else None
            print(i, effort, q, target, path.stat().st_size, equal, error,
                  int(bool(Image.open(path).info.get("progressive"))), flush=True)


cwd = os.getcwd()
with tempfile.TemporaryDirectory() as work:
    os.chdir(work)
    try:
        if int(start) < 0:
            for w, h in [(1, 1), (17, 9), (257, 311), (65535, 1), (1, 65535)]:
                for sampling in range(3):
                    run(-1, Image.fromarray(np.random.default_rng(42).integers(
                        256, size=(h, w, 3), dtype=np.uint8)), sampling)
        else:
            for index in range(int(start), int(stop)):
                size = 200 + index * 397 % 901
                with Image.open(photos[index]) as original:
                    original.draft("RGB", (2 * size, 2 * size))
                    rgb = original.convert("RGB")
                rgb.thumbnail((size, size), Image.Resampling.LANCZOS)
                run(index, rgb, 2)
    finally:
        os.chdir(cwd)
