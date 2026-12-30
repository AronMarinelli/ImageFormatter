using System.Text;

namespace ImageFormatter.Signing;

internal struct CanonicalAddress
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const string Hex = "0123456789ABCDEF";
    private const int SignatureNameLength = 9;
    private const int MaxByteArrayLength = 0x7FFFFFC7;
    internal const int SignatureSize = 43;
    internal byte[] Message;
    internal int SignatureStart;
    internal int SignatureLength;

    private readonly struct Pair(string name, int start, int length) : IComparable<Pair>
    {
        internal readonly string Name = name;
        internal readonly int Start = start;
        internal readonly int Length = length;
        public int CompareTo(Pair other) => string.CompareOrdinal(Name, other.Name);
    }

    internal static bool TryCreate(string target, bool verify, out CanonicalAddress address)
    {
        address = new() { SignatureStart = -1 };
        if (string.IsNullOrEmpty(target) || target[0] != '/' || target.Contains('#'))
        {
            return false;
        }

        int question = target.IndexOf('?');
        if (verify && (question < 0 || !HasCandidate(target, question)))
        {
            return false;
        }

        try
        {
            return address.Parse(target, question, verify);
        }
        catch (ArgumentException)
        {
            // Strict UTF-8 conversion also rejects byte counts exceeding Int32.MaxValue.
            return false;
        }
    }

    private static bool HasCandidate(string target, int question)
    {
        int start = question + 1;
        while (start < target.Length)
        {
            int end = target.IndexOf('&', start);
            if (end < 0)
            {
                end = target.Length;
            }

            int equals = end - SignatureSize - 1;
            if (equals - start is >= SignatureNameLength and <= (3 * SignatureNameLength) && target[equals] == '=')
            {
                return true;
            }

            start = end + 1;
        }

        return false;
    }

    private bool Parse(string target, int question, bool verify)
    {
        int pathEnd = question < 0 ? target.Length : question;
        int next = question < 0 ? target.Length : question + 1;
        var pairs = new List<Pair>();
        byte[] bytes = new byte[Utf8.GetByteCount(target)];
        int used = 0;
        long size = 3;
        for (int start = 1; start <= pathEnd;)
        {
            int end = target.IndexOf('/', start, pathEnd - start);
            if (end < 0)
            {
                end = pathEnd;
            }
            else if (start == end)
            {
                return false;
            }

            bytes[used++] = (byte)'/';
            size++;
            int segment = used;
            if (!Decode(target, start, end, bytes, ref used, ref size, path: true))
            {
                return false;
            }

            if (used - segment is 1 or 2 && bytes[segment] == '.' && bytes[used - 1] == '.')
            {
                return false;
            }

            start = end + 1;
        }
        int pathLength = used;

        while (next < target.Length)
        {
            int start = next;
            int end = target.IndexOf('&', start);
            if (end < 0)
            {
                end = target.Length;
            }
            else if (end == target.Length - 1)
            {
                return false;
            }

            next = end + 1;
            int equals = target.IndexOf('=', start, end - start);
            if (equals <= start)
            {
                return false;
            }

            int pairStart = used;
            long previousSize = size;
            if (!Decode(target, start, equals, bytes, ref used, ref size, name: true))
            {
                return false;
            }

            string name = Utf8.GetString(bytes, pairStart, used - pairStart);
            int length = end - equals - 1;
            if (name == "signature")
            {
                if (SignatureStart >= 0 || (verify && length != SignatureSize))
                {
                    return false;
                }

                SignatureStart = equals + 1;
                SignatureLength = length;
                if (!verify && !Decode(target, equals + 1, end, bytes, ref used, ref size))
                {
                    return false;
                }

                used = pairStart;
                size = previousSize;
                continue;
            }

            int value = used;
            if (!Decode(target, equals + 1, end, bytes, ref used, ref size))
            {
                return false;
            }

            size += 2;
            pairs.Add(new(name, pairStart, used - value));
        }

        if ((verify && SignatureStart < 0) || size > MaxByteArrayLength)
        {
            return false;
        }

        pairs.Sort();
        Message = new byte[(int)size];
        Message[0] = (byte)'v';
        Message[1] = (byte)'1';
        Message[2] = (byte)'\n';
        int position = 3;
        Encode(bytes, 0, pathLength, ref position, path: true);
        string? previous = null;
        foreach (var pair in pairs)
        {
            if (pair.Name == previous)
            {
                return false;
            }

            Message[position++] = (byte)(previous is null ? '?' : '&');
            int nameLength = Utf8.GetByteCount(pair.Name);
            Encode(bytes, pair.Start, nameLength, ref position);
            Message[position++] = (byte)'=';
            Encode(bytes, pair.Start + nameLength, pair.Length, ref position);
            previous = pair.Name;
        }
        return true;
    }

    private static bool Decode(string target, int start, int end, byte[] bytes, ref int used,
        ref long size, bool path = false, bool name = false)
    {
        int first = used;
        int limit = first + Utf8.GetBytes(target, start, end - start, bytes, first);
        for (int i = first; i < limit; i++)
        {
            byte b = bytes[i];
            if (b == '%')
            {
                if (limit - i < 3)
                {
                    return false;
                }

                int value = (Digit(bytes[i + 1]) << 4) | Digit(bytes[i + 2]);
                if (value < 0)
                {
                    return false;
                }

                b = (byte)value;
                i += 2;
            }
            else if (!path && b == '+')
            {
                b = 32;
            }

            if (b < 32 || b == 127 || (name && b > 127) || (path && (b == '/' || b == '\\')))
            {
                return false;
            }

            if (name && b >= 'A' && b <= 'Z')
            {
                b += 32;
            }

            bytes[used++] = b;
            size += Unreserved(b) ? 1 : 3;
        }
        _ = Utf8.GetCharCount(bytes, first, used - first);
        return true;
    }

    private static int Digit(byte b) => (char)b switch
    {
        >= '0' and <= '9' => b - '0',
        >= 'a' and <= 'f' => b - 'a' + 10,
        >= 'A' and <= 'F' => b - 'A' + 10,
        _ => -1
    };

    private static bool Unreserved(byte b) => (char)b is >= 'a' and <= 'z' or >= 'A' and <= 'Z'
        or >= '0' and <= '9' or '-' or '.' or '_' or '~';

    private readonly void Encode(byte[] source, int start, int length, ref int position, bool path = false)
    {
        for (int i = start; i < start + length; i++)
        {
            byte b = source[i];
            if (Unreserved(b) || (path && b == '/'))
            {
                Message[position++] = b;
            }
            else
            {
                Message[position++] = (byte)'%';
                Message[position++] = (byte)Hex[b >> 4];
                Message[position++] = (byte)Hex[b & 15];
            }
        }
    }
}
