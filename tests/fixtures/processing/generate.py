from pathlib import Path

import numpy as np
from PIL import Image

rng = np.random.default_rng(601)
y, x = np.mgrid[:240, :360]
light = np.exp(-((x - 102)**2 + (y - 65)**2) / 1800)
ridge = 123 + 17*np.sin(x/32) + 7*np.sin(x/11)
land = y > ridge
grain = rng.normal(size=x.shape)
texture = grain * 9 + 12*np.sin(x/4+y/7) + 5*np.sin(x*2)
rgb = np.stack([
    np.where(land, 75+texture, 70+y+90*light),
    np.where(land, 115+texture, 125+y*.65+70*light),
    np.where(land, 49+texture*.6, 190+y*.35+40*light)
], axis=-1)
for _ in range(50):
    cx, cy = rng.uniform([0, 170], [360, 240])
    radius = rng.uniform(2, 13)
    z = ((x-cx)**2 + (y-cy)**2) / radius**2
    shade = 0.6 + 0.35*np.sqrt(np.maximum(0, 1-z)) - (x-cx)/radius*.2
    rgb[z < 1] = shade[z < 1, None] * [242, 98, 36]
scene = Image.fromarray(np.uint8(np.clip(rgb + grain[..., None]*2, 0, 255)))
with Path(__file__).with_name("landscape.bin").open("wb") as stream:
    for plane in scene.convert("YCbCr").split():
        stream.write(plane.tobytes())
        for method in (Image.Resampling.LANCZOS, Image.Resampling.BICUBIC):
            stream.write(plane.resize((137, 91), method).tobytes())
