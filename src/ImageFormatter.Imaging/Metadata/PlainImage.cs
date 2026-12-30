using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Metadata;

/// <summary>Recognizes a file that can be passed on as it is: the pictures alone, without metadata, a colour profile, a second
/// kind of picture or anything after the end. A file in doubt does not match.</summary>
internal static class PlainImage
{
    internal static bool Matches(ReadOnlySpan<byte> file) => file switch
    {
        [255, 216, ..] => Jpeg(file[2..]),
        [(byte)'G', (byte)'I', (byte)'F', ..] => Gif(file),
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', ..] => WebP(file),
        _ => file.StartsWith(Png.PngChunk.Signature) && PngChunks(file[8..])
    };

    private static bool Jpeg(ReadOnlySpan<byte> rest)
    {
        while (rest.Length >= 4 && rest[0] == 0xFF)
        {
            byte marker = rest[1];
            int length = ReadUInt16BigEndian(rest[2..]);
            if (length < 2 || length > rest.Length - 2)
            {
                return false;
            }
            var content = rest.Slice(4, length - 2);
            bool allowed = marker switch
            {
                // T.81 B.2.2 to B.2.4. A longer record than its fields need can hold text.
                0xDB => QuantizationTables(content),
                0xC4 => HuffmanTables(content),
                0xDA => content.Length >= 1 && content.Length == 4 + 2 * content[0],
                0xDD => content.Length == 2,
                0xC0 or 0xC1 or 0xC2 => content.Length >= 6 && content[5] is 1 or 3 && content.Length == 6 + 3 * content[5],
                // Anything longer holds a thumbnail.
                0xE0 => content.Length == 14 && content.StartsWith("JFIF\0"u8),
                0xEE => content.Length == 12 && content.StartsWith("Adobe"u8),
                _ => false
            };
            if (!allowed)
            {
                return false;
            }
            rest = rest[(length + 2)..];
            if (marker != 0xDA)
            {
                continue;
            }

            while (true)
            {
                int next = rest.IndexOf((byte)0xFF);
                if (next < 0 || next + 1 >= rest.Length)
                {
                    return false;
                }
                if (rest[next + 1] is not (0 or (>= 0xD0 and <= 0xD7)))
                {
                    rest = rest[next..];
                    break;
                }
                rest = rest[(next + 2)..];
            }
            if (rest[1] == 0xD9)
            {
                return rest.Length == 2;
            }
        }
        return false;
    }

    private static bool QuantizationTables(ReadOnlySpan<byte> rest)
    {
        while (!rest.IsEmpty)
        {
            int length = rest[0] < 16 ? 65 : 129;
            if (rest.Length < length)
            {
                return false;
            }
            rest = rest[length..];
        }
        return true;
    }

    private static bool HuffmanTables(ReadOnlySpan<byte> rest)
    {
        while (!rest.IsEmpty)
        {
            if (rest.Length < 17)
            {
                return false;
            }
            int length = 17;
            foreach (byte count in rest.Slice(1, 16))
            {
                length += count;
            }
            if (rest.Length < length)
            {
                return false;
            }
            rest = rest[length..];
        }
        return true;
    }

    private static bool PngChunks(ReadOnlySpan<byte> rest)
    {
        int color = -1;
        uint colors = 0;
        while (rest.Length >= 12)
        {
            uint length = ReadUInt32BigEndian(rest);
            var type = rest.Slice(4, 4);
            if (length > (uint)rest.Length - 12)
            {
                return false;
            }
            if (type.SequenceEqual("IEND"u8))
            {
                return rest.Length == 12;
            }
            if (type.SequenceEqual("IHDR"u8) && length == 13 && color < 0)
            {
                color = rest[8 + 9];
            }
            else if (type.SequenceEqual("PLTE"u8) && length is > 0 and <= 768 && length % 3 == 0 && colors == 0)
            {
                colors = length / 3;
            }
            // PNG third edition 11.3. A longer record than its fields need can hold text.
            else if (!type.SequenceEqual("IDAT"u8) && !(type.SequenceEqual("sRGB"u8) && length == 1) &&
                !(type.SequenceEqual("pHYs"u8) && length == 9) && !(type.SequenceEqual("tRNS"u8) && color switch
                {
                    0 => length == 2,
                    2 => length == 6,
                    3 => length <= colors,
                    _ => false
                }))
            {
                return false;
            }
            rest = rest[((int)length + 12)..];
        }
        return false;
    }

    private static bool Gif(ReadOnlySpan<byte> file)
    {
        if (file.Length < 13)
        {
            return false;
        }
        var rest = file[13..];
        if (!Skip(ref rest, ColorTable(file[10])))
        {
            return false;
        }
        while (!rest.IsEmpty)
        {
            switch (rest)
            {
                case [0x3B]:
                    return true;
                case [0x21, 0xF9, 4, _, _, _, _, 0, ..]:
                    rest = rest[8..];
                    break;
                case [0x21, 0xFF, 11, ..] when rest.Length >= 19 && rest[14..].StartsWith((ReadOnlySpan<byte>)[3, 1]) && rest[18] == 0 &&
                    (rest[3..].StartsWith("NETSCAPE2.0"u8) || rest[3..].StartsWith("ANIMEXTS1.0"u8)):
                    rest = rest[19..];
                    break;
                case [0x2C, _, _, _, _, _, _, _, _, var flags, ..]:
                    // The code size follows the colour table, then blocks that each start with their length.
                    if (!Skip(ref rest, 10 + ColorTable(flags) + 1))
                    {
                        return false;
                    }
                    int length;
                    do
                    {
                        if (rest.IsEmpty)
                        {
                            return false;
                        }
                        length = rest[0];
                        if (!Skip(ref rest, length + 1))
                        {
                            return false;
                        }
                    }
                    while (length != 0);
                    break;
                default:
                    return false;
            }
        }
        return false;

        static int ColorTable(byte flags) => (flags & 0x80) != 0 ? 3 << ((flags & 7) + 1) : 0;

        static bool Skip(ref ReadOnlySpan<byte> rest, int count)
        {
            if (count > rest.Length)
            {
                return false;
            }
            rest = rest[count..];
            return true;
        }
    }

    private static bool WebP(ReadOnlySpan<byte> file)
    {
        if (file.Length < 20 || !file[8..].StartsWith("WEBP"u8) || ReadUInt32LittleEndian(file[4..]) != file.Length - 8)
        {
            return false;
        }
        var rest = file[12..];
        bool extended = rest.StartsWith("VP8X"u8);
        while (rest.Length >= 8)
        {
            uint length = ReadUInt32LittleEndian(rest[4..]);
            long end = 8L + length + (length & 1);
            if (end > rest.Length)
            {
                return false;
            }
            const byte transparency = 0x10;
            bool picture = rest.StartsWith("VP8 "u8) || rest.StartsWith("VP8L"u8);
            bool allowed = picture || (extended && (rest.StartsWith("ALPH"u8) ||
                (rest.StartsWith("VP8X"u8) && length == 10 && (rest[8] & ~transparency) == 0)));
            if (!allowed)
            {
                return false;
            }
            rest = rest[(int)end..];
            if (picture)
            {
                return rest.IsEmpty;
            }
        }
        return false;
    }
}
