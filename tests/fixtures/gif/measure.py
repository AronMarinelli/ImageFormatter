"""Prepare with a work directory and ten local photo paths, then score with just the directory."""
import random
import sys
from pathlib import Path
import numpy as np
from PIL import Image, ImageDraw

folder = Path(sys.argv[1])


def drawing(seed):
    rng = random.Random(seed)
    image = Image.new("RGB", (1024, 768), "white")
    draw = ImageDraw.Draw(image)
    for i in range(60):
        x, y = rng.randrange(960), rng.randrange(704)
        color = tuple(rng.randrange(256) for _ in range(3))
        box = (x, y, x + rng.randrange(30, 240), y + rng.randrange(30, 240))
        if i % 2:
            draw.ellipse(box, fill=color, outline="black", width=4)
        else:
            draw.rounded_rectangle(box, radius=14, fill=color)
    return image


def save(image, name):
    pixels = np.asarray(image.convert("RGB").resize((256, 192), Image.Resampling.LANCZOS))
    pixels.transpose(0, 2, 1).tofile(folder / (name + ".rgb"))


def score(path):
    original = np.fromfile(path, dtype=np.uint8).reshape(192, 3, 256).transpose(0, 2, 1)
    image = Image.fromarray(original)

    def mse(output):
        return np.mean((original.astype(float) - np.asarray(output.convert("RGB"))) ** 2)

    with Image.open(path.with_suffix(".gif")) as result:
        ours = mse(result)
    errors = [mse(image.quantize(256, method, kmeans=1, dither=Image.Dither.NONE))
              for method in (Image.Quantize.MEDIANCUT, Image.Quantize.MAXCOVERAGE, Image.Quantize.FASTOCTREE)]
    print(path.stem, round(ours, 3), [round(x, 3) for x in errors], flush=True)
    return ours, min(errors)


if len(sys.argv) > 2:
    assert len(sys.argv) == 12
    folder.mkdir(exist_ok=True)
    for i, photo in enumerate(sys.argv[2:]):
        with Image.open(photo) as source:
            save(source, f"photo{i}")
            if i == 3:
                pan = np.array(source.convert("RGB").resize((928, 600)))
                # The full-update probe must change even coincidentally identical neighbours.
                for x in range(4, pan.shape[1]):
                    same = np.all(pan[:, x] == pan[:, x - 4], axis=1)
                    pan[same, x, 2] ^= 1
                assert np.all(np.any(pan[:, 4:] != pan[:, :-4], axis=2))
                pan.transpose(0, 2, 1).tofile(folder / "pan.bin")
        save(drawing(i), f"drawing{i}")
else:
    for group in ("photo", "drawing"):
        values = [score(folder / f"{group}{i}.rgb") for i in range(10)]
        ours, best = np.mean(values, axis=0)
        print(group, ours, best, ours / best)
