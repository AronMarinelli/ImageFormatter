using System.Globalization;

namespace ImageFormatter.Signing.Tests;

[TestClass]
public sealed class ImageUrlSignerTests
{
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly ImageUrlSigner Signer = new(Key);

    [TestMethod]
    [DataRow("/", "/")]
    [DataRow("/A/%7e?b=2&A=1", "/A/~?a=1&b=2")]
    [DataRow("/A/~?a=1%26b=2", "/A/~?a=1%26b%3D2")]
    [DataRow("/é/🌍?preset=a+b%2Bcẞ", "/%C3%A9/%F0%9F%8C%8D?preset=a%20b%2Bc%E1%BA%9E")]
    public void PythonAnswers(string input, string canonical)
    {
        CheckAnswer(input, canonical);
    }

    private static string KnownSignature(string canonical)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "signing", "answers.txt");
        return File.ReadLines(path).Select(line => line.Split(' ')).Single(parts => parts[0] == canonical)[1];
    }

    private static void CheckAnswer(string input, string canonical)
    {
        string expected = KnownSignature(canonical);
        string signed = input + (input.Contains('?') ? "&" : "?") + "signature=" + expected;
        Assert.AreEqual(signed, Signer.Sign(input));
        Assert.IsTrue(Signer.Verify(signed));
    }

    [TestMethod]
    public void SortsNamesOrdinally()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            CheckAnswer("/?max_height=20&max-width=10", "/?max-width=10&max_height=20");
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(1)]
    public void ChecksActualSignatureLength(int change)
    {
        string signed = Signer.Sign("/?background=" + new string('a', 43));
        Assert.IsTrue(Signer.Verify(signed));
        Assert.IsFalse(Signer.Verify(change < 0 ? signed.Remove(signed.Length - 1) : signed + "a"));
    }

    [TestMethod]
    public void RejectsDel()
    {
        Assert.Throws<ArgumentException>(() => Signer.Sign("/%7F"));
        Assert.Throws<ArgumentException>(() => Signer.Sign("/?preset=\u007f"));
    }

    [TestMethod]
    public void RejectsFragmentOutsideSignature()
    {
        string signed = Signer.Sign("/?preset=a%23b");
        Assert.IsFalse(Signer.Verify(signed.Replace("%23", "#")));
    }

    [TestMethod]
    [DataRow("%")]
    [DataRow("%FF")]
    [DataRow("%00")]
    public void RejectsMalformedExistingSignature(string value)
    {
        Assert.Throws<ArgumentException>(() => Signer.Sign("/?signature=" + value));
    }

    [TestMethod]
    [DataRow("\\")]
    [DataRow(" ")]
    [DataRow("\t")]
    [DataRow("\u007f")]
    [DataRow("\u0085")]
    public void RejectsInvalidAuthority(string character)
    {
        Assert.Throws<ArgumentException>(() => Signer.Sign("https://a" + character + "b/"));
    }

    [TestMethod]
    public void OnlyHttpAndHttps()
    {
        Assert.Throws<ArgumentException>(() => Signer.Sign("ftp://example.invalid/"));
        Assert.Throws<ArgumentException>(() => Signer.Sign("http://a\ud800/"));
        foreach (string scheme in new[] { "HtTp", "HTTPS" })
        {
            string prefix = scheme + "://example.invalid";
            Assert.AreEqual(prefix + Signer.Sign("/"), Signer.Sign(prefix + "/"));
        }
    }

    [TestMethod]
    public void RejectsNonAsciiNames()
    {
        string signature = KnownSignature("/%C3%A9/%F0%9F%8C%8D?q=a%20b%2Bc&%E1%BA%9E=%2F");
        foreach (string name in new[] { "ẞ", "%E1%BA%9E" })
        {
            string target = "/é/🌍?" + name + "=%2f&q=a+b%2Bc";
            Assert.Throws<ArgumentException>(() => Signer.Sign(target));
            Assert.IsFalse(Signer.Verify(target + "&signature=" + signature));
        }
    }

    [TestMethod]
    public void NullArgumentsNamePublicParameter()
    {
        Assert.AreEqual("keys", Assert.Throws<ArgumentNullException>(() => new ImageUrlSigner(null!)).ParamName);
        Assert.AreEqual("keys", Assert.Throws<ArgumentNullException>(() => new ImageUrlSigner(Key, null!)).ParamName);
        Assert.AreEqual("keys", Assert.Throws<ArgumentNullException>(() => ImageUrlSigner.FromBase64(null!)).ParamName);
        Assert.AreEqual("keys", Assert.Throws<ArgumentNullException>(() => ImageUrlSigner.FromBase64(Convert.ToBase64String(Key), null!)).ParamName);
        Assert.AreEqual("url", Assert.Throws<ArgumentNullException>(() => Signer.Sign(null!)).ParamName);
        Assert.IsFalse(Signer.Verify(null!));
    }

    [TestMethod]
    public void PreservesText()
    {
        string token = Signer.Sign("/A/~?a=1&b=2").Split('=').Last();
        string url = "https://EXAMPLE.invalid:443/A/%7E?B=2&%53ignature=old&a=1#?x";
        Assert.AreEqual(url.Replace("old", token), Signer.Sign(url));
        Assert.IsTrue(Signer.Verify("/A/%7E?B=2&%53ignature=" + token + "&a=1"));
        Assert.AreEqual("https://example.invalid" + Signer.Sign("/").Remove(0, 1), Signer.Sign("https://example.invalid"));
        Assert.AreEqual(Signer.Sign("/"), Signer.Sign("/?"));
        Assert.IsTrue(Signer.Verify(Signer.Sign("/?%73%69%67%6E%61%74%75%72%65=")));
        Assert.Throws<ArgumentException>(() => Signer.Sign("/#\ud800"));
        Assert.IsTrue(Signer.Verify(Signer.Sign("/?a=?")));
    }

    [TestMethod]
    public void EquivalenceAndChanges()
    {
        string signed = Signer.Sign("/A/+?B=2&a=é+x&empty=");
        string suffix = signed.Substring(signed.LastIndexOf('&'));
        Assert.IsTrue(Signer.Verify("/A/%2b?empty=&%61=%C3%A9%20x&b=2" + suffix));
        foreach (string change in new[] { "/a/+?B=2&a=é+x&empty=", "/A/%20?B=2&a=é+x&empty=",
            "/A/+?B=2&a=é%2Bx&empty=", "/A/+?B=2&a=é+x", "/A/+?B=2&a=é+x&empty=&extra=",
            "/A/+?B=2&a=é+x&empty=x", "/A/+?B=3&a=é+x&empty=", "/A/+?C=2&a=é+x&empty=" })
        {
            Assert.IsFalse(Signer.Verify(change + suffix));
        }
    }

    [TestMethod]
    public void RefusesAmbiguity()
    {
        string suffix = Signer.Sign("/").Substring(2);
        foreach (string bad in new[] { "", "a", "//", "/a//b", "/.", "/%2E.", "/a/../", "/%2f", "/%5C", "/\\",
            "/%", "/%a", "/%1Z", "/%Z1", "/%FF", "/%C0%AF", "/%ED%A0%80", "/\ud800", "/?a=\udfff",
            "/%00", "/?=1", "/?x", "/?x=1&", "/?x=1&&a=", "/?a=%", "/?A=1&%61=2", "/?signature=x&SIGNATURE=y" })
        {
            Assert.Throws<ArgumentException>(() => Signer.Sign(bad));
            Assert.IsFalse(Signer.Verify(bad + (bad.Contains('?') ? "&" : "?") + suffix));
        }
        Assert.IsFalse(Signer.Verify(null!));
        Assert.IsFalse(Signer.Verify("/"));
    }

    [TestMethod]
    public void SignatureMustBeUniqueAndExact()
    {
        string signed = Signer.Sign("/");
        foreach (string change in new[] { signed.Substring(0, signed.Length - 1), signed + "=", signed + "#",
            signed + "&%73ignature=", signed + new string('a', 1_000_000), signed.Replace("g-", "b-"),
            signed.Remove(signed.Length - 1) + "1" })
        {
            Assert.IsFalse(Signer.Verify(change));
        }
        Assert.IsTrue(Signer.Verify(Signer.Sign("/?q=" + new string('é', 100_000))));
    }

    [TestMethod]
    public void RotationAndOwnership()
    {
        byte[] replacement = new byte[32];
        var server = new ImageUrlSigner(Key, replacement);
        var writer = ImageUrlSigner.FromBase64(Convert.ToBase64String(replacement), Convert.ToBase64String(Key));
        var retired = new ImageUrlSigner(replacement);
        replacement[0]++;
        string old = Signer.Sign("/");
        string current = writer.Sign(old);
        Assert.AreEqual(old, server.Sign("/"));
        Assert.IsTrue(server.Verify(old));
        Assert.IsTrue(server.Verify(current));
        Assert.IsTrue(writer.Verify(old));
        Assert.IsTrue(retired.Verify(current));
        Assert.IsFalse(retired.Verify(old));
        Assert.IsFalse(Signer.Verify(current));
    }

    [TestMethod]
    public void RejectsBadKeysWithoutDisclosure()
    {
        Assert.Throws<ArgumentException>(() => new ImageUrlSigner());
        Assert.Throws<ArgumentException>(() => ImageUrlSigner.FromBase64());
        Assert.Throws<ArgumentException>(() => new ImageUrlSigner(Key, new byte[31]));
        foreach (string secret in new[] { "invalid-private-text", Convert.ToBase64String(new byte[31]) })
        {
            var error = Assert.Throws<ArgumentException>(() => ImageUrlSigner.FromBase64(Convert.ToBase64String(Key), secret));
            Assert.IsFalse(error.ToString().Contains(secret));
            Assert.IsFalse(error.ToString().Contains(Convert.ToBase64String(Key)));
        }
    }

    [TestMethod]
    public void ConcurrentRoundTrips()
    {
        Parallel.For(0, 32, seed =>
        {
            var random = new Random(seed);
            for (int i = 0; i < 100; i++)
            {
                string address = $"/p{random.Next()}?n{random.Next()}=v{random.Next()}";
                string signed = Signer.Sign(address);
                Assert.IsTrue(Signer.Verify(signed));
                Assert.IsFalse(Signer.Verify(signed.Replace("/p", "/x")));
                Assert.IsFalse(Signer.Verify(signed.Replace("?n", "?x")));
                Assert.IsFalse(Signer.Verify(signed.Replace("=v", "=x")));
            }
        });
    }
}
