"""Make eight deterministic 320-square screening images and video-range input."""
from PIL import Image, ImageDraw
import numpy as np

rng = np.random.default_rng(2027)
n = 320
y, x = np.indices((n, n))
r = np.hypot(x - 88, y - 214)
grain = rng.normal(0, 3, (n, n))
terrain = sum(np.asarray(Image.fromarray(rng.normal(0, 32 * (6 / k)**.5, (k, k)).astype('f'))
                         .resize((n, n), 3)) for k in (6, 13, 30, 70, 127))
for index, signal in enumerate((
        45*np.sin(.13*x+.2*y)+25*np.cos(.4*y),
        terrain+30*np.tanh((y-180+terrain)/6),
        50*np.cos(r*.45)+20*np.sin(r*.11),
        75*np.tanh(5*np.sin(.19*x+.12*y)),
        terrain*.4+np.where((x+3*y)%47<3, 80, -10),
        30*np.cos(.015*x)+35*np.cos(.017*y),
        30*np.sin(.038*x+.06*y)+terrain*.5,
        45*np.sin(.08*y+.1*terrain)+10*np.cos(.14*x))):
    base = signal + 125 + grain
    rgb = np.stack((base + 18*np.cos(y*.03), base, base + 14*np.sin(x*.06)), 2)
    image = Image.fromarray(rgb.clip(0, 255).astype('u1'))
    if index in (5, 6):
        draw = ImageDraw.Draw(image)
        for j in range(12, 300, 24):
            if index == 5:
                draw.arc((j-100, 4, j+92, 310), 20, 310, fill='white', width=3)
            else:
                draw.text((10, j), 'Sketch 24   sample 6789', fill='black', font_size=17)
    image.save(f'n{index}.png')
    # ITU-R BT.601-7 studio swing with rounded coefficients.
    red, green, blue = np.asarray(image, dtype=float).transpose(2, 0, 1)
    with open(f'n{index}.raw', 'wb') as output:
        for i, channel in enumerate((16+.257*red+.504*green+.098*blue,
                                     128-.148*red-.291*green+.439*blue,
                                     128+.439*red-.368*green-.071*blue)):
            if i:
                channel = channel.reshape(n//2, 2, n//2, 2).mean((1, 3))
            channel.round().astype('u1').tofile(output)
