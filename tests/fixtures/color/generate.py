"""Run with Python 3.11 and PIL 12 with colour management enabled."""
from io import BytesIO
from itertools import product
from pathlib import Path
from struct import pack
from zlib import compress, crc32
from PIL import Image, ImageCms

root = Path(__file__).parent


def fixed(*values):
    return b''.join(pack('>i', round(x * 65536)) for x in values)


def block(name, payload):
    return name + bytes(4) + payload


def profile(mode, tags):
    data = bytearray(128)
    data[8] = 4
    data[12:24] = b'scnr' + mode.encode().ljust(4) + b'XYZ '
    data[24:36] = pack('>6H', 2026, 1, 1, 12, 0, 0)
    data[36:40] = b'acsp'
    white = fixed(.9642, 1, .8249)
    data[68:80] = white
    tags[b'wtpt'] = block(b'XYZ ', white)
    for name in (b'desc', b'cprt'):
        text = 'Synthetic'.encode('utf-16be')
        tags[name] = block(b'mluc', pack('>II4sII', 1, 12, b'enUS', len(text), 28) + text)
    data += pack('>I', len(tags))
    body = b''
    offset = 132 + 12 * len(tags)
    for name, tag in tags.items():
        data += name + pack('>II', offset + len(body), len(tag))
        body += tag + bytes(-len(tag) % 4)
    data += body
    data[:4] = pack('>I', len(data))
    return data


def matrix():
    tags = {}
    for c, xyz in zip((b'r', b'g', b'b'), primaries):
        tags[c+b'XYZ'] = block(b'XYZ ', fixed(*xyz))
        tags[c+b'TRC'] = block(b'para', bytes(4) + fixed(2.2))
    return profile('RGB', tags)


def table(n, kind):
    grid = 5
    depth = 1 if kind == 'mft1' else 2
    head = bytes([n, 3, grid, 0]) + fixed(1, 0, 0, 0, 1, 0, 0, 0, 1)
    if depth == 2:
        head += pack('>HH', 2, 2)
        ramp = bytes.fromhex('0000ffff')
    else:
        ramp = bytes(range(256))
    cells = bytearray()
    for point in product(range(grid), repeat=n):
        rgb = [x/4 for x in point[:3]]
        if n == 4:
            rgb = [(1-x)*(1-point[3]/4) for x in rgb]
        for row in zip(*primaries):
            v = sum(a*b for a, b in zip(row, rgb))
            cells += round(v * (128 if depth == 1 else 32768)).to_bytes(depth, 'big')
    if kind == 'mAB ':
        identity = block(b'curv', bytes(4))
        payload = bytes([n, 3, 0, 0]) + pack('>5I', 32, 0, 0, 68+n*12, 68)
        payload += identity*(3+n) + bytes([grid]*n) + bytes(16-n) + bytes([2, 0, 0, 0]) + cells
    else:
        payload = head + ramp*n + cells + ramp*3
    return profile('CMYK' if n == 4 else 'RGB', {b'A2B0': block(kind.encode(), payload)})


primaries = [(.5, .25, .02), (.32, .68, .10), (.1442, .07, .7049)]
for name, data in [('matrix', matrix()), ('rgb', table(3, 'mft2')),
                   ('byte', table(3, 'mft1')), ('cmyk', table(4, 'mAB '))]:
    mode = 'CMYK' if name == 'cmyk' else 'RGB'
    image = Image.frombytes(mode, (64, 64), bytes((i*71 + i//17*23 + i*i//97) % 256
                                                 for i in range(4096*len(mode))))
    result = ImageCms.profileToProfile(image, BytesIO(data), ImageCms.createProfile('sRGB'),
                                       outputMode='RGB', flags=ImageCms.Flags.NOOPTIMIZE)
    (root / (name+'.icc')).write_bytes(data)
    (root / (name+'.bin')).write_bytes(image.tobytes()+result.tobytes())
    if mode == 'CMYK':
        sample = Image.new(mode, (9, 7), (20, 50, 90, 110))
        sample.save(root/'ink.jpg', quality=100)
        sample.save(root/'profile.jpg', quality=100, progressive=True, icc_profile=data)

for value in range(1, 9):
    exif = Image.Exif()
    exif[274] = value
    for ext in ['jpg', 'png', 'webp']:
        Image.new('RGB', (3, 2)).save(root/f'{value}.{ext}', exif=exif)


def chunk(name, data):
    return pack('>I', len(data)) + name + data + pack('>I', crc32(name+data))


png = (root/'1.png').read_bytes()
gamma = chunk(b'gAMA', pack('>I', 100000))
space = chunk(b'sRGB', bytes(1))
icc = chunk(b'iCCP', b'custom\0\0'+compress(matrix()))
broken = chunk(b'iCCP', b'custom\0\0bad')
prim = chunk(b'cHRM', pack('>8I', 31270, 32900, 64000, 33000, 30000, 60000, 15000, 6000))
for name, chunks in [('gamma', gamma+prim), ('srgb', gamma+space),
                     ('priority', gamma+space+icc), ('fallback', gamma+broken)]:
    (root/(name+'.png')).write_bytes(png[:33]+chunks+png[33:])

gray = profile('GRAY', {b'kTRC': block(b'curv', pack('>I3H', 3, 0, 16384, 65535))})
(root/'gray.icc').write_bytes(gray)

tags = {}
srgb = [(.4360747, .2225045, .0139322), (.3850649, .7168786, .0971045),
        (.1430804, .0606169, .7141733)]
for c, xyz in zip((b'r', b'g', b'b'), srgb):
    tags[c+b'XYZ'] = block(b'XYZ ', fixed(*xyz))
    tags[c+b'TRC'] = block(b'para', pack('>HH', 3, 0) +
                           fixed(2.4, 1/1.055, .055/1.055, 1/12.92, .04045))
(root/'srgb.icc').write_bytes(profile('RGB', tags))


def decode(i):
    x = i / 255
    linear = x/12.92 if x <= .04045 else ((x+.055)/1.055)**2.4
    return pack('>H', round(linear*65535))


ramp = b''.join(decode(i) for i in range(256))
plateau = b''.join(decode(128 if 128 < i < 192 else i) for i in range(256))
tags[b'rTRC'] = block(b'curv', pack('>I', 256) + plateau)
(root/'plateau.icc').write_bytes(profile('RGB', tags))

for name, red, grid in [('table-srgb', ramp, 9), ('table-plateau', plateau, 2)]:
    header = bytes([3, 3, grid, 0]) + fixed(1, 0, 0, 0, 1, 0, 0, 0, 1) + pack('>HH', 256, 2)
    vertices = b''.join(pack('>H', round(32768*sum(a*b for a, b in zip(row, point))/(grid-1)))
                        for point in product(range(grid), repeat=3) for row in zip(*srgb))
    payload = header + red + ramp*2 + vertices + pack('>HH', 0, 65535)*3
    (root/(name+'.icc')).write_bytes(profile('RGB', {b'A2B1': block(b'mft2', payload)}))

# Supply inverted raw components for Y=50, Cb=140, Cr=120, K=200.
stream = BytesIO()
Image.new('CMYK', (9, 7), (205, 115, 135, 55)).save(stream, 'JPEG', quality=100)
ycck = bytearray(stream.getvalue())
ycck[ycck.index(b'Adobe')+11] = 2
(root/'ycck.jpg').write_bytes(ycck)
