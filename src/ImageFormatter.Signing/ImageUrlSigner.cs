using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace ImageFormatter.Signing;

/// <summary>Thread-safe. Signatures cover the path and query only, with no expiry or visitor binding.</summary>
public sealed class ImageUrlSigner
{
    private readonly byte[][] _keys;

    /// <summary>Copies keys of at least 32 bytes each. The first signs and all verify.</summary>
    /// <exception cref="ArgumentNullException">The key array or an element is null.</exception>
    /// <exception cref="ArgumentException">No keys were supplied or a key is shorter than 32 bytes.</exception>
    public ImageUrlSigner(params byte[][] keys)
    {
        RequireKeys(keys);
        _keys = new byte[keys.Length][];
        for (int i = 0; i < keys.Length; i++)
        {
            byte[] key = keys[i];
            if (key.Length < 32)
            {
                throw new ArgumentException("Each key must contain at least 32 bytes.", nameof(keys));
            }

            _keys[i] = (byte[])key.Clone();
        }
    }

    private static void RequireKeys<T>(T[] keys) where T : class
    {
        if (keys is null || Array.IndexOf(keys, null) >= 0)
        {
            throw new ArgumentNullException(nameof(keys));
        }

        if (keys.Length == 0)
        {
            throw new ArgumentException("Supply at least one signing key.", nameof(keys));
        }
    }

    /// <summary>Each Base64 key must decode to at least 32 bytes. The first signs and all verify.</summary>
    /// <exception cref="ArgumentNullException">The key array or an element is null.</exception>
    /// <exception cref="ArgumentException">No keys were supplied, Base64 is invalid or a decoded key is shorter than 32 bytes.</exception>
    public static ImageUrlSigner FromBase64(params string[] keys)
    {
        RequireKeys(keys);
        try
        {
            return new ImageUrlSigner(Array.ConvertAll(keys, Convert.FromBase64String));
        }
        catch (FormatException)
        {
            throw new ArgumentException("Invalid Base64 signing key.", nameof(keys));
        }
    }

    /// <exception cref="ArgumentNullException"><paramref name="url"/> is null.</exception>
    /// <exception cref="ArgumentException">The URL is malformed, ambiguous or uses an unsupported scheme.</exception>
    public string Sign(string url)
    {
        if ((url ?? throw new ArgumentNullException(nameof(url))).Length == 0)
        {
            throw new ArgumentException("Supply an address.", nameof(url));
        }

        for (int i = 0; i < url.Length; i++)
        {
            if (char.IsSurrogate(url[i]))
            {
                if (!char.IsSurrogatePair(url, i))
                {
                    throw new ArgumentException("Invalid Unicode text.", nameof(url));
                }

                i++;
            }
        }

        int fragment = url.IndexOf('#');
        int end = fragment < 0 ? url.Length : fragment;
        int start = 0;
        if (url[0] != '/')
        {
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                start = "https://".Length;
            }
            else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                start = "http://".Length;
            }
            else
            {
                throw new ArgumentException("Expected an HTTP or HTTPS URL or rooted path.", nameof(url));
            }

            int authority = start;
            while (start < end && url[start] is not ('/' or '?'))
            {
                if (url[start] is ' ' or '\\' || char.IsControl(url[start]))
                {
                    throw new ArgumentException("Invalid authority.", nameof(url));
                }

                start++;
            }
            if (start == authority)
            {
                throw new ArgumentException("Missing authority.", nameof(url));
            }
        }

        string target = url.Substring(start, end - start);
        bool implicitRoot = target.Length == 0 || target[0] == '?';
        if (implicitRoot)
        {
            target = "/" + target;
        }

        if (!CanonicalAddress.TryCreate(target, false, out var address))
        {
            throw new ArgumentException("Invalid or ambiguous path or query.", nameof(url));
        }

        string signature = Compute(_keys[0], address.Message);
        if (address.SignatureStart >= 0)
        {
            int position = start + address.SignatureStart - (implicitRoot ? 1 : 0);
            return url.Remove(position, address.SignatureLength).Insert(position, signature);
        }

        int question = target.IndexOf('?');
        string separator = question < 0 ? "?" : question == target.Length - 1 ? "" : "&";
        return url.Insert(end, separator + "signature=" + signature);
    }

    /// <summary>Pass the original rooted request target before rewriting, without a fragment.</summary>
    public bool Verify(string pathAndQuery)
    {
        if (!CanonicalAddress.TryCreate(pathAndQuery, true, out var address))
        {
            return false;
        }

        bool valid = false;
        foreach (byte[] key in _keys)
        {
            valid |= Matches(Compute(key, address.Message), pathAndQuery, address.SignatureStart);
        }

        return valid;
    }

    private static string Compute(byte[] key, byte[] message)
    {
#if NET10_0_OR_GREATER
        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(key, message, digest);
        return System.Buffers.Text.Base64Url.EncodeToString(digest);
#else
        using var mac = new HMACSHA256(key);
        return Convert.ToBase64String(mac.ComputeHash(message)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static bool Matches(string expected, string target, int offset)
    {
        int difference = 0;
        for (int i = 0; i < CanonicalAddress.SignatureSize; i++)
        {
            difference |= expected[i] ^ target[offset + i];
        }

        return difference == 0;
    }
}
