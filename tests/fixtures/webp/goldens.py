"""Run from the repository with Python 3 and the two independent decoders installed.
The output rows replace the two hashes per case in EncoderTests.
"""
import hashlib
from pathlib import Path
import subprocess
import tempfile
from xml.sax.saxutils import escape

from PIL import Image

root = Path(__file__).resolve().parents[3]
project = root / 'src/ImageFormatter.Imaging/ImageFormatter.Imaging.csproj'
patterns = root / 'tests/ImageFormatter.Imaging.Tests/WebP/Patterns.cs'
driver = """
using System.Buffers;
using ImageFormatter.Imaging.Tests.WebP;
using ImageFormatter.Imaging.WebP;

foreach (var (w,h,p) in new[]{(1,1,0),(15,17,1),(16,16,2),(17,15,3),(650,650,4),(97,81,5),(81,97,6),(384,384,4)})
{
    using var source = Patterns.Make(w,h,p);
    using var reconstruction = Patterns.Make(w,h,0);
    foreach (int q in w==384 ? new[]{75} : p>=5 ? new[]{10} : new[]{0,50,75,90,100})
    {
        string path = $"{w}-{h}-{p}-{q}";
        var writer = new ArrayBufferWriter<byte>();
        int limit=w==384?512:WebPEncoder.RetryAt;
        WebPEncoder.Encode(source,q,WebPEffort.Thorough,writer,true,null,limit,default);
        File.WriteAllBytes(path+".webp",writer.WrittenSpan);
        writer.Clear();
        WebPEncoder.Encode(source,q,WebPEffort.Thorough,writer,true,reconstruction,limit,default);
        File.WriteAllBytes(path+".unfiltered",writer.WrittenSpan);
    }
}
"""


def digest(data):
    return hashlib.sha256(data).hexdigest().upper()


def decode(path):
    return subprocess.check_output(['ffmpeg', '-v', 'error', '-i', str(path),
                                    '-pix_fmt', 'yuv420p', '-f', 'rawvideo', '-'])


def run(folder, code, *args):
    (folder / 'Program.cs').write_text(code)
    (folder / 'gold.csproj').write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <AssemblyName>ImageFormatter.Benchmarks</AssemblyName>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="{escape(str(project))}" />
    <Compile Include="{escape(str(patterns))}" />
  </ItemGroup>
</Project>""")
    subprocess.run(['dotnet', 'run', '--project', 'gold.csproj', '-c', 'Release', '--', *args],
                   cwd=folder, check=True)


def check(folder):
    run(folder, driver)
    for path in sorted(folder.glob('*.webp'), key=lambda p: list(map(int, p.stem.split('-')))):
        w, h, pattern, quality = map(int, path.stem.split('-'))
        with Image.open(path) as image:
            image.load()
            assert image.size == (w, h)
        assert len(decode(path)) == w*h + 2*((w+1)//2)*((h+1)//2)
        unfiltered = path.with_suffix('.unfiltered')
        with Image.open(unfiltered) as image:
            image.load()
        decoded = decode(unfiltered)
        print(f'    [DataRow({w}, {h}, {pattern}, {quality}, '
              f'"{digest(path.read_bytes())}", "{digest(decoded)}")]')


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as scratch:
        check(Path(scratch))
