"""Run from the repository root with an optional directory of photographs."""
import io
import random
import struct
import subprocess
import sys
import tempfile
from pathlib import Path
from xml.sax.saxutils import escape

from PIL import Image, ImageDraw, ImageFont, ImageOps


def graphics(rng):
    for k in range(8):
        size = (461, 297)
        bg = "#00000000" if k % 2 else "white"
        im = Image.new("RGBA", size, bg)
        d = ImageDraw.Draw(im)
        for i in range(40):
            x, y = rng.randrange(390), rng.randrange(230)
            ink = rng.choice(["navy", "teal", "#7d43b7", "orange", "#77124490"])
            if k < 2:
                d.line([(230, 148), (x, y), (x+50, y+28)], ink, 3)
            elif k < 4:
                d.arc((x, y, x+63, y+63), 45, 275, ink, 4)
            elif k < 6:
                d.regular_polygon((x+30, y+30, 30), 6, fill=ink, outline="black")
            else:
                d.rounded_rectangle((x, y, x+70, y+39), 8, ink, outline="navy")
        yield "drawing", im
        font = ImageFont.load_default(size=13+2*k)
        im = Image.new("RGBA", size, bg)
        d = ImageDraw.Draw(im)
        for i in range(9):
            line = ("A walk by the river", "0123456789", "Hello, world!", "North / South")[k//2]
            d.text((5+i*4, i*32), line + "  " + str(i*i), font=font,
                   fill=["black", "teal", "navy"][i % (1+k%3)])
        yield "text", im
        im = Image.new("RGBA", size, bg)
        d = ImageDraw.Draw(im)
        for i in range(12):
            x, y = 8+113*(i%4), 8+96*(i//4)
            if k < 2:
                d.rounded_rectangle((x, y, x+103, y+80), 12, "#204068")
                d.text((x+8, y+20), f"Day {i+1}", fill="white", font=font)
            elif k < 4:
                d.rectangle((0, i*24, 460, i*24+22), fill=["#cdebef", "#eefeff"][i%2])
                d.text((15, i*24), f"Item {i}     {i*73}", font=font, fill="black")
            elif k < 6:
                d.ellipse((x, y, x+73, y+73), "#d8d8df")
                d.pieslice((x, y, x+73, y+73), -90, i*30-90, "#426599")
            else:
                d.line((x, y+70, x+96, y+70), "black", 2)
                d.line([(x+j*8, y+rng.randrange(65)) for j in range(13)], "teal", 2)
        yield "screen", im
        n = (16, 24, 32, 48, 64, 32, 48, 64)[k]
        im = Image.new("RGBA", (n, n))
        d = ImageDraw.Draw(im)
        if k < 2:
            d.line([(1, n//2), (n//3, n-3), (n-1, 2)], "teal", 3)
        elif k < 4:
            d.ellipse((1, 1, n-2, n-2), "orange", outline="black")
            d.line((n//2, 4, n//2, n-5), "black", 2)
        elif k < 6:
            d.regular_polygon((n//2, n//2, n//2-1), 5, fill="navy")
        else:
            d.rounded_rectangle((1, 1, n-2, n-2), 8, "#5577aa")
            d.text((9, 6), "A", font=font, fill="white")
        yield "icon", im
    for size in ((1, 1), (12, 12), (31, 47), (800, 600)):
        yield "solid", Image.new("RGBA", size, "#41579bda")


def slopes():
    for mode in range(4):
        image = Image.new("RGBA", (97, 73), "#123456")
        alpha = bytes(((x*x*y + x*y*y + 7*x) % 101 % 40 * 6, x * (y % 7 + 1), y * (x % 7 + 1),
                       min(255, 2*x + y))[mode] & 255
                      for y in range(73) for x in range(97))
        image.putalpha(Image.frombytes("L", image.size, alpha))
        yield "alpha", image


def lettering():
    for size in (12, 19, 27):
        font = ImageFont.load_default(size=size)
        for dark in (False, True):
            ink, paper, tint = ("#f9fcff", "#19242f", "#23374e") if dark else (
                "#172736", "#ffffff", "#dce6ef")
            for transparent in (False, True):
                for screen in (False, True):
                    pitch = size + 8
                    image = Image.new("RGBA", (539, pitch*9), 0 if transparent else paper)
                    draw = ImageDraw.Draw(image)
                    for j, city in enumerate(("Oslo", "Tirana", "Brussels", "Lisbon", "Venice",
                                              "Athens", "Bremen", "Madrid", "Lyon")):
                        y = j*pitch
                        if screen:
                            if j % 2:
                                draw.rectangle((0, y, 538, y+pitch-1), fill=tint)
                            draw.text((8, y+2), city, fill=ink, font=font)
                            draw.text((180, y+2), f"{j+9:02}:25   Gate {17-j}", fill=ink, font=font)
                            draw.rounded_rectangle((459, y+3, 532, y+pitch-4), 5, "#258c74")
                        else:
                            draw.text((5, y+2), f"{j+1}. Direct flights to {city} on Saturday",
                                      font=font, fill=ink)
                    yield "screen" if screen else "text", image


def cases():
    if sys.argv[1:2] == ["--alpha"]:
        yield from slopes()
        return
    if sys.argv[1:2] == ["--lettering"]:
        yield from lettering()
        return
    rng = random.Random(147)
    for n in (1, 2, 4, 16, 256, 257):
        table = [rng.randbytes(4) for _ in range(n)]
        size = (1, 1) if n == 1 else (101, 57)
        yield "edge", Image.frombytes("RGBA", size, b"".join(
            table[i] if i < n else rng.choice(table) for i in range(size[0]*size[1])))
    for w, h in ((16383, 1), (1, 16383), (127, 99)):
        for mode in ("L", "LA", "RGBA"):
            yield "edge", Image.frombytes(mode, (w, h), rng.randbytes(w*h*len(mode)))
    for k in range(6):
        im = Image.new("RGBA", (173, 101), "#463219")
        im.putalpha(Image.frombytes("L", im.size, bytes(
            (0, 255, x, y, min(255, x+y), 255*((x+y) % 2))[k]
            for y in range(101) for x in range(173))))
        yield "edge", im
    for k in range(4):
        im = Image.new("RGB", (631, 405), "white")
        d = ImageDraw.Draw(im)
        for i in range(60):
            x, y = rng.randrange(530), rng.randrange(300)
            d.ellipse((x, y, x+90, y+90), fill=rng.randrange(1 << 24), outline="navy", width=2)
        yield "drawing", im
        font = ImageFont.load_default(size=15+2*k)
        im = Image.new("RGB", (783, 513), "#f2f4ff")
        d = ImageDraw.Draw(im)
        for y in range(10, 500, 33):
            d.text((12, y), " ".join(str(rng.randrange(10000)) for _ in range(12)),
                   font=font, fill="black")
        yield "text", im
        im = Image.new("RGB", (793, 501), "#f4f4f4")
        d = ImageDraw.Draw(im)
        d.rectangle((0, 0, 792, 60), fill="#263e6c")
        d.text((20, 15), "Monthly totals", font=font, fill="white")
        for i in range(12):
            x = i*62+20
            d.rectangle((x, rng.randrange(90, 380), x+44, 440), fill="#48ab93")
            d.text((x, 450), str(i+1), font=font, fill="black")
        yield "screen", im
        im = Image.new("RGBA", (97, 97))
        d = ImageDraw.Draw(im)
        d.rounded_rectangle((1, 1, 95, 95), radius=15+k, fill="#233355")
        d.polygon([(10, 60), (45, 12+k), (89, 49), (50, 81)], fill="#fb9056")
        d.text((40, 35), str(k), font=font, fill="white")
        yield "icon", im
    if len(sys.argv) == 1:
        yield from graphics(rng)
    else:
        start = int(sys.argv[2]) if len(sys.argv) > 2 else 0
        for path in sorted(Path(sys.argv[1]).glob("*.jpg"))[start:start+5]:
            with Image.open(path) as im:
                if len(sys.argv) > 3:
                    yield "fixed", ImageOps.fit(im.convert("RGB"), (800, 600))
                else:
                    im.thumbnail((800, 800))
                    yield "photo", im.convert("RGB")


def encode(im, **options):
    buf = io.BytesIO()
    im.save(buf, "WEBP", **options)
    return buf.getvalue()


def check(proc):
    totals = {}
    for number, (group, im) in enumerate(cases()):
        if len(sys.argv) > 1 and not sys.argv[1].startswith("--") and group not in ("photo", "fixed"):
            continue
        vp8 = b""
        if "A" in im.getbands() and im.getchannel("A").getextrema()[0] < 255:
            lossy = encode(im.convert("RGB"))
            assert lossy[12:16] == b"VP8 "
            vp8 = lossy[20:20+int.from_bytes(lossy[16:20], "little")]
            if group == "alpha" and number == 0:
                Path(__file__).with_name("slopes.vp8").write_bytes(vp8)
        proc.stdin.write(struct.pack("<iii", *im.size, len(im.getbands())))
        for plane in im.split():
            proc.stdin.write(plane.tobytes())
        proc.stdin.write(struct.pack("<i", len(vp8)) + vp8)
        proc.stdin.flush()
        ref = len(encode(im, lossless=True))
        for effort in ("Fast", "Thorough"):
            ms, allocated, size = struct.unpack("<dqi", proc.stdout.read(20))
            if group in ("icon", "solid", "fixed"):
                print(group, number, effort, size, ref, round(ms, 1))
            actual = Image.open(io.BytesIO(proc.stdout.read(size))).convert("RGBA")
            assert actual.tobytes() == im.convert("RGBA").tobytes(), (group, number, effort)
            if vp8:
                length, = struct.unpack("<i", proc.stdout.read(4))
                encoded = proc.stdout.read(length)
                if group == "alpha" and effort == "Thorough":
                    assert encoded[30:34] == b"ALPH" and encoded[38] == 1+4*number
                extended = Image.open(io.BytesIO(encoded)).convert("RGBA")
                expected = Image.open(io.BytesIO(lossy)).convert("RGBA")
                expected.putalpha(im.getchannel("A"))
                assert extended.tobytes() == expected.tobytes(), (group, number, effort, "alpha")
            stats = totals.setdefault((group, effort), [0]*5)
            totals[group, effort] = [a+b for a, b in zip(stats, (1, size, ref, ms, allocated))]
    proc.stdin.write(bytes(4))
    proc.stdin.flush()
    assert proc.wait() == 0
    for key, (count, size, ref, ms, allocated) in totals.items():
        print(*key, count, size, ref, round(size/ref, 4), round(ms), round(allocated/count/1e6, 3))


with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp)
    project = root / "Check.csproj"
    assembly = Path("artifacts/bin/ImageFormatter.Imaging/release/ImageFormatter.Imaging.dll").resolve()
    project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
    <TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>
    <OutputType>Exe</OutputType><AssemblyName>ImageFormatter.Benchmarks</AssemblyName>
    </PropertyGroup><ItemGroup><Reference Include="ImageFormatter.Imaging">
    <HintPath>{escape(str(assembly))}</HintPath></Reference></ItemGroup></Project>""")
    (root / "Measure.cs").write_bytes(Path(__file__).with_name("Measure.cs").read_bytes())
    subprocess.run(["dotnet", "build", str(project), "-c", "Release"], check=True)
    command = ["dotnet", str(root / "bin/Release/net10.0/ImageFormatter.Benchmarks.dll")]
    if sys.argv[1:2] == ["--cancel"]:
        subprocess.run(command + sys.argv[1:], check=True)
    else:
        with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE) as process:
            check(process)
