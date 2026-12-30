using System.Buffers;
using System.Diagnostics;
using ImageFormatter.Imaging.Gif;

namespace ImageFormatter.Imaging.Tests.Gif;

[TestClass]
public sealed class GifMeasurements
{
    [TestMethod]
    public void Measure_when_requested()
    {
        if (Environment.GetEnvironmentVariable("GIF_MEASURE_DIRECTORY") is not string directory)
        {
            return;
        }

        foreach (var path in Directory.GetFiles(directory, "*.rgb"))
        {
            using var picture = Picture(256, 192);
            byte[] data = File.ReadAllBytes(path);
            int i = 0;
            for (int y = 0; y < picture.Height; y++)
            {
                foreach (var plane in picture.ColorPlanes)
                {
                    data.AsSpan(i, picture.Width).CopyTo(plane.Row(y));
                    i += picture.Width;
                }
            }
            var result = new ArrayBufferWriter<byte>();
            using var still = new GifEncoder(result, null, 128, false);
            still.AddFrame(picture, 0);
            still.Finish();
            File.WriteAllBytes(Path.ChangeExtension(path, ".gif"), result.WrittenSpan.ToArray());
        }

        foreach (var path in Directory.GetFiles(directory, "*.raw"))
        {
            byte[] data = File.ReadAllBytes(path);
            int width = data[0] + data[1] * 256, height = data[2] + data[3] * 256;
            using var picture = Picture(width, height);
            foreach (bool dither in new[] { false, true })
            {
                var result = new ArrayBufferWriter<byte>();
                using var animation = new GifEncoder(result, 0, 128, dither);
                int offset = 4;
                while (offset < data.Length)
                {
                    for (int y = 0; y < height; y++)
                    {
                        var r = picture.ColorPlanes[0].Row(y);
                        var g = picture.ColorPlanes[1].Row(y);
                        var b = picture.ColorPlanes[2].Row(y);
                        for (int x = 0; x < width; x++, offset += 4)
                        {
                            r[x] = data[offset];
                            g[x] = data[offset + 1];
                            b[x] = data[offset + 2];
                        }
                    }
                    animation.AddFrame(picture, 3);
                }
                animation.Finish();
                File.WriteAllBytes(Path.ChangeExtension(path, dither ? ".on.gif" : ".off.gif"), result.WrittenSpan.ToArray());
            }
        }

        string photo = Path.Combine(directory, "pan.bin");
        if (File.Exists(photo))
        {
            var data = File.ReadAllBytes(photo);
            Measure(directory, data, false, false);
            Measure(directory, data, false, true);
            Measure(directory, data, true, false);
        }
    }

    private static void Measure(string directory, byte[] data, bool sparse, bool dither)
    {
        const int Frames = 32;
        using var image = Picture(800, 600);
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, 0, 128, dither);
        var clock = new Stopwatch();
        for (int i = 0; i < Frames; i++)
        {
            int offset = 0;
            for (int y = 0; y < 600; y++)
            {
                foreach (var plane in image.ColorPlanes)
                {
                    if (i == 0 || !sparse || y < 60)
                    {
                        int length = sparse && i > 0 ? 80 : 800;
                        data.AsSpan(offset + i * 4, length).CopyTo(plane.Row(y));
                    }
                    offset += 928;
                }
            }
            clock.Start();
            encoder.AddFrame(image, 3);
            clock.Stop();
        }
        clock.Start();
        encoder.Finish();
        clock.Stop();
        double write = clock.Elapsed.TotalMilliseconds / Frames;
        string original = Path.Combine(directory, sparse ? "sparse.gif" : "baseline.gif");
        if (!File.Exists(original))
        {
            File.WriteAllBytes(original, output.WrittenSpan.ToArray());
        }
        byte[] source = File.ReadAllBytes(original);
        clock.Restart();
        using var decoder = new GifDecoder(source, new(800 * 600 * Frames, 4000000, 50000000, Frames));
        int frames = 0;
        while (decoder.MoveNext())
        {
            frames++;
        }
        Assert.AreEqual(Frames, frames);
        File.AppendAllText(Path.Combine(directory, "times.txt"),
            $"sparse={sparse} dither={dither} write {write:F3} read {clock.Elapsed.TotalMilliseconds / Frames:F3} ms/frame{Environment.NewLine}");
    }

    private static PlanarImage Picture(int width, int height) => new(width, height, ColorModel.Rgb,
        [new(width, height), new(width, height), new(width, height)]);
}
