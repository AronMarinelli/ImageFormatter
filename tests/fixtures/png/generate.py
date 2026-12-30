from pathlib import Path
from struct import pack
from zlib import compress, crc32
from PIL import Image

root = Path(__file__).parent
signature = bytes.fromhex("89504e470d0a1a0a")
passes = [(0,0,8,8),(4,0,8,8),(0,4,4,8),(2,0,4,4),
          (0,2,2,4),(1,0,2,2),(0,1,1,2)]


def chunk(name, data=b''):
    return pack(">I", len(data)) + name + data + pack(">I", crc32(name + data))


def header(w, h, depth, kind, interlace=0):
    return signature + chunk(b'IHDR', pack(">IIBBBBB", w,h,depth,kind,0,0,interlace))


def save(name, prefix, raw, trailer=b''):
    data = compress(raw)
    (root / (name + '.png')).write_bytes(prefix + chunk(b'IDAT', data[:1]) +
        chunk(b'IDAT') + chunk(b'IDAT', data[1:]) + trailer + chunk(b'IEND'))


def fixture(kind, depth, interlace):
    count = {0:1, 2:3, 3:1, 4:2, 6:4}[kind]
    prefix = header(17, 13, depth, kind, interlace)
    if kind == 3:
        prefix += chunk(b'PLTE', bytes((17*i+5)%256 for i in range(3 << depth)))
        prefix += chunk(b'tRNS', bytes([0, 137]))
    raw = bytearray()
    for x0,y0,dx,dy in passes if interlace else [(0,0,1,1)]:
        previous = None
        for y in range(y0,13,dy):
            samples = [(x*33+y*11+c*59) % (1 << min(depth,8))
                       for x in range(x0,17,dx) for c in range(count)]
            if depth == 16:
                row = b''.join(pack('>H', s*257) for s in samples)
            else:
                bits = ''.join(format(s, f'0{depth}b') for s in samples)
                bits += '0' * (-len(bits)%8)
                row = bytes(int(bits[i:i+8],2) for i in range(0,len(bits),8))
            previous = previous or bytes(len(row))
            step = max(1, count*depth//8)
            f = y%5
            raw.append(f)
            for i,v in enumerate(row):
                a = row[i-step] if i >= step else 0
                b = previous[i]
                c = previous[i-step] if i >= step else 0
                p = min([a,b,c], key=lambda n: abs(n-(a+b-c)))
                raw.append((v-[0,a,b,(a+b)//2,p][f])%256)
            previous = row
    name = f'matrix-{kind}-{depth}-{interlace}'
    save(name, prefix, raw)
    with Image.open(root / (name+'.png')) as im:
        if im.mode == 'I;16':
            im = im.point(lambda v: v * (1/257)).convert('L')
        (root / (name+'.rgba')).write_bytes(im.convert('RGBA').tobytes())


for kind, depths in {0:[1,2,4,8,16],2:[8,16],3:[1,2,4,8],4:[8,16],6:[8,16]}.items():
    for depth in depths:
        for interlace in range(2):
            fixture(kind, depth, interlace)

gray = header(2,1,16,0)
save('gray', gray + chunk(b'tRNS', pack('>H',129)), pack('>BHH',0,129,130))
rgb = header(1,1,8,2)
save('rgb', rgb + chunk(b'tRNS',pack('>HHH',1,2,3)), bytes([0,1,2,3]))
save('meta', rgb + chunk(b'gAMA',pack('>I',45455)) + chunk(b'cHRM',pack('>8I',*range(8))) +
     chunk(b'sRGB',bytes([1])), bytes(4), chunk(b'eXIf',b'II*\0'+bytes(4)))
save('profile', rgb + chunk(b'iCCP',b'name\0\0'+compress(b'abcd'*256)), bytes(4))
save('extra', rgb, bytes(100000))
save('filter', rgb, bytes([5,1,2,3]))
save('small', rgb, bytes([0,1,2,3]))
save('animated', rgb + chunk(b'acTL',pack('>II',1,0)), bytes(4),
     chunk(b'fcTL',pack('>IIIIIHHBB',0,1,1,0,0,1,10,0,0)) +
     chunk(b'fdAT',bytes(4-1)+bytes([1])+compress(bytes([0,4,5,6]))))
for i in range(1,7):
    (root / f'short{i}.png').write_bytes(rgb + chunk(b'IDAT',compress(bytes(4))[:-i]) + chunk(b'IEND'))

save('index', header(1,1,1,3) + chunk(b'PLTE', bytes([11,22,33])) +
     chunk(b'tRNS',bytes([0])), bytes([0,128]))
save('fallback', rgb + chunk(b'acTL',pack('>II',1,0)), bytes([0,7,8,9]),
     chunk(b'fcTL',pack('>IIIIIHHBB',0,1,1,0,0,1,10,0,0)) +
     chunk(b'fdAT',pack('>I',1)+compress(bytes([0,4,5,6]))[:-1]))
save('huge',header(2147483647,2147483647,16,6),bytes(1))
save('broken',rgb,bytes(3))
save('missing',header(1,1,8,3),bytes(2))
save('critical',rgb+chunk(b'Zzzz'),bytes(4))
save('baddepth',header(1,1,4,2),bytes(4))

dictionary = bytes.fromhex("78 20 00 00 00 01")
(root / 'dictionary-data.png').write_bytes(rgb + chunk(b'IDAT', dictionary) + chunk(b'IEND'))
save('dictionary-profile', rgb + chunk(b'iCCP', b'name\0\0' + dictionary), bytes([0,1,2,3]))
save('dictionary-frame', rgb + chunk(b'acTL', pack('>II',1,0)), bytes([0,7,8,9]),
     chunk(b'fcTL', pack('>IIIIIHHBB',0,1,1,0,0,1,10,0,0)) +
     chunk(b'fdAT', pack('>I',1) + dictionary))
