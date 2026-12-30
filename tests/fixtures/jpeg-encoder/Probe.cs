using System.Buffers;
using ImageFormatter.Imaging;
using ImageFormatter.Imaging.Jpeg;
using ImageFormatter.Imaging.Jpeg.Encoding;

foreach (string line in File.ReadLines(args[0]))
{
    var fields = line.Split(' ');
    int width = int.Parse(fields[1], System.Globalization.CultureInfo.InvariantCulture);
    int height = int.Parse(fields[2], System.Globalization.CultureInfo.InvariantCulture);
    int divisor = int.Parse(fields[3], System.Globalization.CultureInfo.InvariantCulture);
    Plane[] planes = divisor == 0 ? [new(width, height)] :
        [new(width, height), Chroma(), Chroma()];
    Plane Chroma() => new((width + divisor - 1) / divisor, (height + divisor - 1) / divisor);
    using var image = new PlanarImage(width, height, divisor == 0 ? ColorModel.Gray : ColorModel.YCbCrFullRange, planes);
    using var input = File.OpenRead(fields[0] + ".raw");
    foreach (var plane in planes)
    {
        for (int y = 0; y < plane.Height; y++)
        {
            input.ReadExactly(plane.Row(y));
        }
    }

    foreach (var effort in Enum.GetValues<JpegEffort>())
    {
        foreach (var q in fields.Skip(4))
        {
            string path = $"{fields[0]}-{effort}-{q}";
            var writer = new ArrayBufferWriter<byte>();
            JpegEncoder.Encode(image, int.Parse(q, System.Globalization.CultureInfo.InvariantCulture), effort, writer, default,
                divisor == 1 ? JpegSampling.Yuv444 : JpegSampling.Yuv420);
            File.WriteAllBytes(path + ".jpg", writer.WrittenSpan);
            using var decoded = JpegDecoder.Decode(writer.WrittenSpan, 0, 0, new(10000000, 200000000, 10), default);
            using var result = File.Create(path + ".decoded");
            foreach (var plane in decoded.ColorPlanes)
            {
                for (int y = 0; y < plane.Height; y++)
                {
                    result.Write(plane.Row(y));
                }
            }
        }
    }
}
