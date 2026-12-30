"""Compare synthetic pictures in small batches. See decision 0004."""
import argparse
import io
from pathlib import Path
import subprocess
import tempfile

from PIL import Image

from goldens import run
from pictures import generate


driver = """
using ImageFormatter.Imaging;
using ImageFormatter.Imaging.WebP;
using System.Buffers;
using System.Globalization;

foreach (string id in args.Skip(2))
{
    using var image = new PlanarImage(320,320,ColorModel.YCbCrVideoRange,
        [new Plane(320,320),new Plane(160,160),new Plane(160,160)]);
    using var file = File.OpenRead(id+".raw");
    foreach(var plane in image.ColorPlanes)
    {
        for(int i=0;i<plane.Height;i++)
        {
            file.ReadExactly(plane.Row(i));
        }
    }

    int start = int.Parse(args[0],CultureInfo.InvariantCulture);
    int end = int.Parse(args[1],CultureInfo.InvariantCulture);
    foreach(var effort in new[]{WebPEffort.Fast,WebPEffort.Thorough})
    {
        for(int q=start;q<=end;q++)
        {
            var writer = new ArrayBufferWriter<byte>();
            WebPEncoder.EncodeLossy(image,q,effort,writer,default);
            File.WriteAllBytes($"{id}_{q}_{effort}.webp",writer.WrittenSpan);
        }
    }
}
"""


def compare(folder, name, args):
    source = folder / (name+'.png')
    temp = folder / 'decoded.png'
    original = Image.open(source)
    cache = {}

    def score(data):
        with Image.open(io.BytesIO(data)) as decoded:
            decoded.convert('RGB').save(temp, compress_level=1)
        return float(subprocess.check_output([args.metric, source, temp])), len(data)

    def reference(q):
        if q not in cache:
            buffer = io.BytesIO()
            original.save(buffer, 'WEBP', quality=q)
            cache[q] = score(buffer.getvalue())
        return cache[q]

    def encoded(q, effort):
        return score((folder / f'{name}_{q}_{effort}.webp').read_bytes())

    if args.sweep:
        for q in range(args.sweep[0], args.sweep[1]+1):
            print(name, q, reference(q)[0], encoded(q, 'Fast')[0], encoded(q, 'Thorough')[0])
        return

    for effort in ('Fast', 'Thorough'):
        target, size = encoded(75, effort)
        lo, hi = 0, 100
        while hi-lo > 1:
            mid = (lo+hi)//2
            if reference(mid)[0] < target:
                lo = mid
            else:
                hi = mid
        a, b = reference(lo)
        c, d = reference(hi)
        if not a <= target <= c or a == c:
            raise ValueError(f'No interpolation bracket for {name}')
        equal = b+(d-b)*(target-a)/(c-a)
        print(name, effort, round(target, 3), size, lo, hi, round(equal), round(size/equal, 4))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('metric', help='Absolute path to the SSIMULACRA2 executable')
    parser.add_argument('pictures', nargs='+', type=int, choices=range(32))
    parser.add_argument('--sweep', nargs=2, type=int, metavar=('FIRST', 'LAST'))
    options = parser.parse_args()
    ids = [f'p{i}' for i in options.pictures]
    first, last = options.sweep or (75, 75)
    with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as directory:
        path = Path(directory)
        generate(path)
        run(path, driver, str(first), str(last), *ids)
        for picture in ids:
            compare(path, picture, options)
