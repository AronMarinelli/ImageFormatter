from pathlib import Path
from PIL import Image, ImageDraw

folder = Path(__file__).parent / "pictures"
folder.mkdir(exist_ok=True)
for hour, (name, sky) in enumerate(zip(("dawn", "day", "dusk"), ("#ffad88", "#70d6ff", "#754784"))):
    image = Image.new("RGB", (640, 360), sky)
    pen = ImageDraw.Draw(image)
    x, y = 110 + hour * 205, 56 if hour == 1 else 170
    pen.ellipse((x-42, y-42, x+42, y+42), fill="#ffe790")
    pen.polygon([(0, 250), (160, 160), (350, 240), (430, 135), (640, 240), (640, 360), (0, 360)], fill="#39556c")
    pen.ellipse((-100, 265, 900, 600), fill="#163647")
    image.save(folder / (name + ".jpg"), quality=90)
