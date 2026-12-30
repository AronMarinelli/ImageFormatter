"""Run with Pillow and ffmpeg on PATH."""
import io
import struct
import subprocess
from pathlib import Path
from PIL import Image


def picture(w, h, alpha, palette):
    im = Image.new("RGBA" if alpha else "RGB", (w, h))
    for y in range(h):
        for x in range(w):
            a = (x*7 + y*3) % 255 + 1 if alpha else 255
            if palette:
                im.putpixel((x, y), (x % 3 * 120, y % 4 * 60, 34, 255))
            else:
                im.putpixel((x, y), ((x*y) % 256, (x*5+y) % 256, (x^y) % 256, a))
    return im


with Path(__file__).with_name("cases.bin").open("wb") as file:
    for lossless in (False, True):
        for i, size in enumerate([(1,1),(3,7),(15,16),(16,17),(33,29),(66,47),
                                  (79,31),(53,65),(87,87),(120,97),(207,101)]):
            alpha = i % 2 == 1
            im = picture(*size, alpha, i in (4,8))
            encoded = io.BytesIO()
            im.save(encoded, "WEBP", method=i%7, quality=i*10, lossless=lossless)
            data = encoded.getvalue()
            if lossless:
                planes = b"".join(channel.tobytes() for channel in im.split())
            else:
                planes = subprocess.run(
                    ["ffmpeg", "-v", "error", "-threads", "1", "-i", "pipe:0",
                     "-threads", "1", "-f", "rawvideo", "-pix_fmt",
                     "yuva420p" if alpha else "yuv420p", "pipe:1"],
                    input=data, capture_output=True, check=True, timeout=4).stdout
            file.write(struct.pack("<II", len(data), len(planes)))
            file.write(data)
            file.write(planes)

def chunk(name, body):
    return name + struct.pack("<I", len(body)) + body + bytes(len(body) % 2)


def run(data, *args):
    return subprocess.run(["ffmpeg", "-v", "error", "-threads", "1", *args, "pipe:1"],
                          input=data, capture_output=True, check=True, timeout=4).stdout


with Path(__file__).with_name("cases.bin").open("ab") as file:
    def save(data, expected):
        file.write(struct.pack("<II", len(data), len(expected)))
        file.write(data)
        file.write(expected)

    for i, slices in enumerate([1, 2, 4, 8]):
        w, h = 63 + i*2, 133
        im = picture(w, h, False, False)
        ivf = run(im.tobytes(), "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{w}x{h}",
                  "-i", "pipe:0", "-threads", "1", "-c:v", "libvpx", "-slices", str(slices),
                  "-deadline", "realtime" if i%2 else "good", "-cpu-used", str(4*i),
                  "-crf", str(4+16*i), "-f", "ivf")
        expected = run(ivf, "-i", "pipe:0", "-threads", "1", "-f", "rawvideo", "-pix_fmt", "yuv420p")
        frame = chunk(b"VP8 ", ivf[44:])
        save(chunk(b"RIFF", b"WEBP"+frame), expected)
        ext = chunk(b"VP8X", bytes([16,0,0,0,w-1,0,0,h-1,0,0]))
        alpha = bytes((x*3+y*5) % 256 for y in range(h) for x in range(w))
        filtered = bytearray([i*4+16])
        for j, a in enumerate(alpha):
            x, y = j%w, j//w
            if not i or j == 0:
                p = 0
            elif not y or (x and i == 1):
                p = alpha[j-1]
            elif not x or i == 2:
                p = alpha[j-w]
            else:
                p = max(0, min(255, alpha[j-1]+alpha[j-w]-alpha[j-w-1]))
            filtered.append((a-p) % 256)
        save(chunk(b"RIFF", b"WEBP"+ext+chunk(b"ALPH", filtered)+frame), expected+alpha)

    im = Image.new("RGBA", (35, 29))
    im.paste(picture(15, 13, True, False), (6, 8))
    encoded = io.BytesIO()
    im.save(encoded, "WEBP", save_all=True, append_images=[picture(35, 29, True, False)],
            lossless=True, duration=100, icc_profile=b"profile", exif=b"metadata")
    save(encoded.getvalue(), b"".join(channel.tobytes() for channel in im.split()))

    mixed = picture(257, 177, False, False)
    mixed.paste(picture(128, 177, False, True), (0, 0))
    encoded = io.BytesIO()
    mixed.save(encoded, "WEBP", lossless=True, quality=100, method=6)
    save(encoded.getvalue(), b"".join(channel.tobytes() for channel in mixed.split()))

# Optional argument is a shared encoder library with the WebP 1.3.2 public ABI.
import ctypes as ct
import sys


class Settings(ct.Structure):
    _fields_ = [("lossless", ct.c_int), ("quality", ct.c_float),
                ("method", ct.c_int), ("hint", ct.c_int), ("size", ct.c_int),
                ("psnr", ct.c_float), ("segments", ct.c_int), ("sns", ct.c_int),
                ("strength", ct.c_int), ("sharpness", ct.c_int), ("normal", ct.c_int),
                ("rest", ct.c_int * 64)]


writer = ct.CFUNCTYPE(ct.c_int, ct.c_void_p, ct.c_size_t, ct.c_void_p)


class Picture(ct.Structure):
    _fields_ = [("argb_mode", ct.c_int), ("space", ct.c_int),
                ("width", ct.c_int), ("height", ct.c_int),
                ("planes", ct.c_void_p * 3), ("strides", ct.c_int * 2),
                ("alpha", ct.c_void_p), ("alpha_stride", ct.c_int),
                ("padding", ct.c_uint * 2), ("argb", ct.c_void_p),
                ("stride", ct.c_int), ("reserved", ct.c_uint * 3),
                ("write", writer), ("rest", ct.c_void_p * 64)]


def encode(lib, im, index):
    buf = bytearray()

    @writer
    def write(ptr, count, picture):
        buf.extend(ct.string_at(ptr, count))
        return 1

    settings = Settings()
    pic = Picture()
    if not lib.WebPConfigInitInternal(ct.byref(settings), 0, ct.c_float(12+index*10), 0x020f):
        raise RuntimeError("Encoder settings ABI mismatch")
    if not lib.WebPPictureInitInternal(ct.byref(pic), 0x020f):
        raise RuntimeError("Picture ABI mismatch")
    settings.method = (index+2) % 7
    settings.segments = 1+index%4
    settings.strength = 100-12*index
    settings.sharpness = index
    settings.normal = index//4
    pic.width, pic.height = im.size
    pic.write = write
    try:
        if not lib.WebPPictureImportRGB(ct.byref(pic), im.tobytes(), im.width*3):
            raise RuntimeError("RGB import failed")
        if not lib.WebPEncode(ct.byref(settings), ct.byref(pic)):
            raise RuntimeError("Encoding failed")
    finally:
        lib.WebPPictureFree(ct.byref(pic))
    return bytes(buf)


if len(sys.argv) > 1:
    lib = ct.CDLL(sys.argv[1])
    with Path(__file__).with_name("cases.bin").open("ab") as file:
        for i in range(8):
            data = encode(lib, picture(87+i, 81, False, False), i)
            save(data, run(data, "-i", "pipe:0", "-threads", "1",
                           "-f", "rawvideo", "-pix_fmt", "yuv420p"))
