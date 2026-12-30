"""Recreate the 32 screening inputs in the current directory."""
from pathlib import Path
import numpy as np
from PIL import Image, ImageDraw

n = 320
y, x = np.indices((n, n))
radius = np.hypot(x-108, y-195)
angle = np.arctan2(y-195, x-108)


def texture(rng, levels, amplitude, exponent):
    field = np.zeros((n, n), dtype=float if levels[0] == 4 else np.float32)
    for k in levels:
        noise = rng.normal(0, amplitude*(levels[0]/k)**exponent, (k, k))
        field += np.asarray(Image.fromarray(noise.astype('f')).resize((n, n), 3))
    return field


def picture(rgb):
    return Image.fromarray(rgb.clip(0, 255).astype('u1'))


def first(i, rng):
    a = texture(rng, [4, 9, 18, 40, 90, 160], 42, .54)
    signal = [a, 60*np.sin(x*.31+a*.05), ((x//12+y//12)%2)*130-65+a*.3,
              50*np.sin(np.hypot(x-160, y-160)**1.25*.12), a*.28,
              ((x+y*2)%65)*2-65, a*.45+np.where(a>0, 45, -45), x*.4-64+a*.1][i]
    rgb = np.stack((signal+a*.23, signal, signal-a*.32), 2)
    image = picture(rgb+127+rng.normal(0, 3, (n, n, 1)))
    if i in (4, 7):
        draw = ImageDraw.Draw(image)
        for j in range(0, n, 21):
            if i == 4:
                draw.text((3, j), 'Hill country   0123456   detail   Fine lines',
                          fill='black', font_size=15)
            else:
                draw.ellipse((j, j//2, j+72, j//2+110), outline='white', width=2)
        image = picture(np.asarray(image)+rng.normal(0, 2, (n, n, 1)))
    return image


def remaining(i, rng):
    a = texture(rng, [7, 15, 29, 60, 130], 40, .45)
    signal = [
        np.sin(angle*37)*75, np.cos(radius*.4)*84, np.sign(np.sin(radius*.38+angle*3))*84,
        (x%19<2)*150-65, np.sin(x*.52+y*.32)*85, np.sign(np.sin(x*.7)*np.sin(.41*y))*78,
        np.sin(a*.12)*66, np.sin(.09*y+a*.01)*40+a*.46, a*.14, a*.18, a*.22, a*.1,
        a*.72, 75*np.tanh(a*.1), (y//20%2)*65+a*.33-33, np.sin(x*.14+a*.05)*40+np.sin(.4*y)*36,
        *(np.sign(np.sin(x*f)*np.sin(.41*y))*90 for f in (.35, .55, .83)),
        a*.15, a*.15, a*.15, np.sign(np.sin(x*.31+y*.63))*85,
        np.sign(np.sin(x*.32)*np.cos(y*.32))*97
    ][i-8]
    image = picture(123+np.stack((signal+a*.24, signal-a*.08, signal+a*.12), 2))
    draw = ImageDraw.Draw(image)
    for j in range(0, n, {27: 11, 28: 23, 29: 29}.get(i, 17)):
        if i == 16:
            draw.text((8, j), 'Milk and Honey 77834   56%   Frame', font_size=14, fill=(10,20,45))
        elif i == 17:
            draw.arc((j-20, j//3, j+122, j//3+180), 10, 331, fill='black', width=1)
        elif i in (18, 27, 28, 29):
            draw.line([(j, 0), (n-j, n)], fill='white', width=3)
        elif i == 19:
            draw.rectangle((j, j, j+76, j+63), outline=(255,80,40), width=2)
    return picture(np.asarray(image)+rng.normal(0, 2.4, (n, n, 1)))


def generate(folder):
    for start, end, seed in [(0, 8, 99), (8, 24, 814972), (24, 32, 814972)]:
        rng = np.random.default_rng(seed)
        for i in range(start, end):
            image = first(i, rng) if i < 8 else remaining(i, rng)
            image.save(folder / f'p{i}.png')
            # ITU-R BT.601-7 studio swing, coefficients rounded to three decimal places.
            r, g, b = np.asarray(image, dtype=float).transpose(2, 0, 1)
            with (folder / f'p{i}.raw').open('wb') as output:
                for c, plane in enumerate((16+.257*r+.504*g+.098*b,
                                           128-.148*r-.291*g+.439*b,
                                           128+.439*r-.368*g-.071*b)):
                    if c:
                        plane = plane.reshape(n//2, 2, n//2, 2).mean((1, 3))
                    plane.round().astype('u1').tofile(output)


if __name__ == '__main__':
    generate(Path.cwd())
