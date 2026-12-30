using System.Buffers;
using System.Security.Cryptography;
using ImageFormatter.Imaging.WebP;

namespace ImageFormatter.Imaging.Tests.WebP;

[TestClass]
public sealed class EncoderTests
{
    [TestMethod]
    [DataRow(1, 1, 0, 0, "395CD1381F197161DD367423EAB92454DBCB45E62B15CC8BEE638B392B41A921", "72ACA93CDA99319117E570A14D084701AC7BD10DB53296DD5D5DEAE689EF5F13")]
    [DataRow(1, 1, 0, 50, "7EE73E00B682E212266A2E0325C801B8319F4203D801BF21C0AF991406EBE6A1", "D8A4552556505E5ABEF5A6970858E3C3E4280C15F064E6A2EDEC9971B1417080")]
    [DataRow(1, 1, 0, 75, "828419D4A3BE00BB4794E11384CB523AC0F4F10B7C96AC983368D366E9CC6ECF", "A9D282C5F99639F0B72CEE576E0CBDB37FC36633386FC72904515FB7BFF9D563")]
    [DataRow(1, 1, 0, 90, "D0FA740FA2630465533A6C9DE7BC2726AAC5ED898828171D93903E45C56E392E", "A3574B1EC0462351B1583C19F5FD001129FBFCCB3ACD89EB36FA1F5EA8C63F72")]
    [DataRow(1, 1, 0, 100, "61B285D391C6DA04C379E7DF5A2A7DAF356E0620584101EFBFB6898DA287B9C7", "A9D282C5F99639F0B72CEE576E0CBDB37FC36633386FC72904515FB7BFF9D563")]
    [DataRow(15, 17, 1, 0, "8C2CD2709CC3A88F7CA4B6EE451B89907DAD63ACEB25446418666AD96301BDF5", "4C7EFA8E0719F3287F5E8816A02929D5A659244331484841FA5520ABB388707F")]
    [DataRow(15, 17, 1, 50, "089BB4871D2E085617F5548CE45103BC304C3A2A758B9B375C38726BA47FED99", "43DAF4B011F9FF69985F5C3557050516EB2F1F8C13AD024D5A5024144C21650A")]
    [DataRow(15, 17, 1, 75, "F89FDF0A0FDF9C0B8DC0CEC45A4E9A3147DA52427B09B52D6CA890F5F22D9714", "11AABA0F48C690CB3EF76E906C781363DF8781FC3FFE65A54C31347FEC7AE8F0")]
    [DataRow(15, 17, 1, 90, "C821A4355CF218F6D9EC9BC1DC7B6023BA380054FFD853B1298E2E06645BE2F2", "691896DDD69EEB89A181DCD1FC111404567B894BD4E4337AAF9B503130903CA6")]
    [DataRow(15, 17, 1, 100, "6C94C7C57E5E40AF878309B7D37D34B2BBABB8E4AA6F89CA9593C95AFBEEF45A", "B64E0266E913E1C4D628C20CDF63E0C8FAB9DC8EE8B71587951EFEC4EC1076C6")]
    [DataRow(16, 16, 2, 0, "312DBFB3ED250D4CAD93C8647E77D1BE09CFE8962E292C8D5E0CBD0058B48A2C", "58D7E47EAF9A5EDB28B0AD3AA15693376EED9CE0D51C1DB27460AF1E1BAC40CB")]
    [DataRow(16, 16, 2, 50, "6E2379782BB5D68B0313CEDAF2BE96B473A471308D78C4239C7CE36BF074A1C8", "D58C416E070D26CCD4E350A9DCDA0CBE1782B29CBDD3689C34E2483012B23073")]
    [DataRow(16, 16, 2, 75, "EBF0E94BFA3208E3DD589EFC6B43B800E33E0285694C59CBD0C97461AA1BD974", "124E12D45E35BED8C397A08846F4AC2E3466AD20A0F0F0AB04909E2E42D1AFEB")]
    [DataRow(16, 16, 2, 90, "10CC0E4AE52CCCB2BB68212829C855DD7B786FE8422D5F476E17A7158D35BCF4", "C5B96FDC34F0CBE041C1FBFBB87E97F442FB74EC2B05759BE86F2977AC59F8FA")]
    [DataRow(16, 16, 2, 100, "B079CD605E21A761ED517B236ED8C0ECE804DABD13B36873B5A3D363F978349F", "93BA1455B119D6923B5A063F8DF37CE675CD1F838595BEE905A3A81081414662")]
    [DataRow(17, 15, 3, 0, "15C33DB039D29A97FE1F777437D8749765F78B401050AB2B5D57C70CB9404F7F", "1E69DA04B19364799D415AA1FE74DAA36541B1D867CB72C20E435B9B03C1BCD2")]
    [DataRow(17, 15, 3, 50, "2062657BF2E7CE8AF8A14259380EF5AA1B8EA8A5B9E0B8B481C4D01FBBCF78C7", "8CC1C59E57D9A103381CE645C5BDDD25B8FFC0431E980AB9F87619D453911633")]
    [DataRow(17, 15, 3, 75, "73B8263868AF2EF690C67204AA053B3B9B98FA52070685A025B0A0240E86A17E", "FB0196C77A27B8FCB7E3DEB22696D162F9BF0252CB6F8657E5B4DFDC1B29D203")]
    [DataRow(17, 15, 3, 90, "ABACE9DDEEE3EE4EEE409431859E25AF7752FB6F572625359324D4D262BD91FA", "B1A4DC8916D0947BB23EC74EDB2014FD82E8785FD85A22E670D5FA56C84110E6")]
    [DataRow(17, 15, 3, 100, "5F454D02514FEEA31C89101BD80351EDFF23DE416B910C0F07BDBD2AC184EBFD", "8F924E8AA3A143796D968C05C11F7E04475EBEC3B279CD9EEB2C431EE752346E")]
    [DataRow(81, 97, 6, 10, "AA88D05B4AAFFA1C266DFDC3FD39B51754378618C9BC75BDB5CF66F9F4297BDA", "964CCF31832BA4A78F67A15D9E7F98627DB144EBDD016331DC6FE72FE1EC2964")]
    [DataRow(97, 81, 5, 10, "B76E0263908EC945BCE32677B67C150B5AFF4A56F80D5B0B47EC5A813E845A92", "1F6DAB5CEA9B542E62CA0978BF9BB3545E69BA06B0ABCCC329E6367FD385348D")]
    [DataRow(384, 384, 4, 75, "561C3F206FC0E47826A50E20082621CFE7C8880D0BC6E15534E01295CB43B167", "85ECDD84BE85AA3D859D177D407548EF80BB1E8CC06065B97DCB8BC02146EAC5")]
    [DataRow(650, 650, 4, 0, "4730AD1FFB3A62BF416482B927A5FE74A60B8B5D988EDA8073471DBC4F2757AD", "ECF1B89B6B0635267D8F53606917AF5FF0BB830CDE7BA1E5A6F53193918DF33A")]
    [DataRow(650, 650, 4, 50, "D9ADB987774C1294025321F9C04945444FAE07D5497D5058ADBB30B9B4BBE1A7", "CB85F4E9668FC8D421E7A6A03DB0E3CFE250F14C831AE74382D251FDF8E7886C")]
    [DataRow(650, 650, 4, 75, "6B866C7C0DA85A147FD8F5695E4088E67D1618C0D02BC09C36DBF5A60EFA3008", "13C64C954AA395E2F16CD2B78321695069ACF0523AF472954442719FBBC0E493")]
    [DataRow(650, 650, 4, 90, "7F942EC009CB284EC0E2E091703C5502E2F8FEFEE50DA283F4C3535640EEE1D3", "FF67426AE82A11FB6B3DA417DFBE488007E3B1497E947C285909260969A45E0F")]
    [DataRow(650, 650, 4, 100, "CA7DBA1F88863D040D9B5DC14D643F149BD3BEEAEA4ADF936C11897DE3F531B5", "F496143011B516A1E5A290E02378E28A006415C9E24AFBE918A0A6CF5147BA92")]
    public void Key_frame_and_unfiltered_reconstruction_match_goldens(int w, int h, int pattern, int quality,
        string encoded, string decoded)
    {
        using var source = Patterns.Make(w, h, pattern);
        using var reconstruction = Patterns.Make(w, h, 0);
        var writer = new ArrayBufferWriter<byte>();
        int limit = w == 384 ? 512 : WebPEncoder.RetryAt;
        WebPEncoder.EncodeLossy(source, quality, WebPEffort.Thorough, writer, default);
        if (limit == 512)
        {
            int length = (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(writer.WrittenSpan[20..]) & 0xFFFFFF) >> 5;
            Assert.IsTrue(length > limit);
            Assert.AreNotEqual(encoded, Convert.ToHexString(SHA256.HashData(writer.WrittenSpan)));
            writer.Clear();
            WebPEncoder.Encode(source, quality, WebPEffort.Thorough, writer, true, null, 1, default);
            Assert.AreEqual(encoded, Convert.ToHexString(SHA256.HashData(writer.WrittenSpan)));
            writer.Clear();
            WebPEncoder.Encode(source, quality, WebPEffort.Thorough, writer, true, null, limit, default);
        }
        Assert.AreEqual(encoded, Convert.ToHexString(SHA256.HashData(writer.WrittenSpan)));
        writer.Clear();
        WebPEncoder.Encode(source, quality, WebPEffort.Thorough, writer, false, null, limit, default);
        Assert.AreEqual(encoded, Convert.ToHexString(SHA256.HashData(writer.WrittenSpan)));
        writer.Clear();
        WebPEncoder.Encode(source, quality, WebPEffort.Thorough, writer, true, reconstruction, limit, default);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var plane in reconstruction.ColorPlanes)
        {
            for (int i = 0; i < plane.Height; i++)
            {
                hash.AppendData(plane.Row(i));
            }
        }

        Assert.AreEqual(decoded, Convert.ToHexString(hash.GetHashAndReset()));
    }

    [TestMethod]
    [DataRow(16383, 1)]
    [DataRow(1, 16383)]
    [DataRow(127, 81)]
    public void Repeated_encodes_are_identical(int width, int height)
    {
        using var image = Patterns.Make(width, height, 1);
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        WebPEncoder.EncodeLossy(image, 75, WebPEffort.Thorough, first, default);
        WebPEncoder.EncodeLossy(image, 75, WebPEffort.Thorough, second, default);
        Assert.IsTrue(first.WrittenSpan.SequenceEqual(second.WrittenSpan));
    }

    [TestMethod]
    [DataRow(40, 29, 0)]
    [DataRow(40, -30, -1)]
    [DataRow(80, 50, 0)]
    [DataRow(80, -51, -1)]
    [DataRow(81, 51, 0)]
    [DataRow(81, 52, 1)]
    public void Ac_threshold_limits_the_extra_zero_interval(int step, int input, int expected)
    {
        foreach (bool simd in new[] { false, true })
        {
            var data = new int[16];
            var levels = new int[16];
            data[1] = input;
            Transform.Quantize(data, levels, step, step, simd);
            Assert.AreEqual(expected, levels[1]);
            Assert.AreEqual(expected * step, data[1]);
        }
    }

    [TestMethod]
    public void Block_kernels_match_scalar_for_extremes_and_random_residuals()
    {
        Span<int> scalar = stackalloc int[16], vector = stackalloc int[16];
        Span<int> levels = stackalloc int[16], accelerated = stackalloc int[16];
        var random = new Random(91);
        for (int q = 0; q <= 114; q++)
        {
            for (int pattern = 0; pattern < 32; pattern++)
            {
                for (int i = 0; i < scalar.Length; i++)
                {
                    scalar[i] = pattern switch
                    {
                        0 => -255,
                        1 => 255,
                        2 => (i & 1) == 0 ? 255 : -255,
                        3 => i < 8 ? 255 : -255,
                        _ => random.Next(-255, 256)
                    };
                }
                scalar.CopyTo(vector);
                Transform.Forward(scalar, false);
                Transform.Forward(vector, true);
                Assert.IsTrue(scalar.SequenceEqual(vector));
                int dc = Tables.Dc[q], ac = Tables.Ac[q];
                bool hasAc = Transform.Quantize(scalar, levels, dc, ac, false);
                Assert.AreEqual(hasAc, Transform.Quantize(vector, accelerated, dc, ac, true));
                Assert.IsTrue(levels.SequenceEqual(accelerated));
                Assert.IsTrue(scalar.SequenceEqual(vector));
                Transform.Inverse(scalar, false);
                if (hasAc)
                {
                    Transform.Inverse(vector, true);
                }
                else
                {
                    vector.Fill(vector[0]);
                }
                Assert.IsTrue(scalar.SequenceEqual(vector));
            }
        }
    }

    [TestMethod]
    [DataRow(257, 129)]
    [DataRow(1, 2065)]
    [DataRow(2065, 1)]
    [DataRow(513, 257)]
    [DataRow(1, 8209)]
    [DataRow(8209, 1)]
    public void Fast_sampling_is_identical_with_and_without_simd(int width, int height)
    {
        using var source = Patterns.Make(width, height, 4);
        var scalar = new ArrayBufferWriter<byte>();
        var accelerated = new ArrayBufferWriter<byte>();
        WebPEncoder.Encode(source, 75, WebPEffort.Fast, scalar, false, null, default);
        WebPEncoder.Encode(source, 75, WebPEffort.Fast, accelerated, true, null, default);
        Assert.IsTrue(scalar.WrittenSpan.SequenceEqual(accelerated.WrittenSpan));
    }

    [TestMethod]
    public void Half_sample_chroma_extent_preserves_the_final_sample()
    {
        using var original = Patterns.Make(17, 15, 2);
        using var cropped = new PlanarImage(17, 15, ColorModel.YCbCrVideoRange, original.ColorPlanes.ToArray(),
            colorExtents: [new(17, 15), new(8.5, 7.5), new(8.5, 7.5)]);
        var full = new ArrayBufferWriter<byte>();
        var partial = new ArrayBufferWriter<byte>();
        WebPEncoder.EncodeLossy(original, 75, WebPEffort.Fast, full, default);
        WebPEncoder.Encode(cropped, 75, WebPEffort.Fast, partial, false, null, default);
        Assert.IsTrue(full.WrittenSpan.SequenceEqual(partial.WrittenSpan));
    }

    [TestMethod]
    [DataRow(2, 0)]
    [DataRow(3, 1)]
    [DataRow(6, 1)]
    [DataRow(7, 2)]
    [DataRow(12, 2)]
    [DataRow(13, 3)]
    [DataRow(16, 3)]
    [DataRow(17, 3)]
    public void Activity_uses_visible_pairs_at_partial_edges(int difference, int expected)
    {
        using var plane = new Plane(21, 19);
        for (int y = 16; y < 19; y++)
        {
            for (int x = 16; x < 21; x++)
            {
                plane.Row(y)[x] = (byte)(((x + y) & 1) * difference);
            }
        }

        Assert.AreEqual(expected, WebPEncoder.Activity(plane, 16, 16));
        Assert.AreEqual(0, WebPEncoder.Activity(plane, 20, 16));
        Assert.AreEqual(0, WebPEncoder.Activity(plane, 16, 18));
    }

    [TestMethod]
    public void One_large_step_does_not_make_a_smooth_block_textured()
    {
        using var plane = new Plane(16, 16);
        for (int i = 0; i < 16; i++)
        {
            plane.Row(i)[..8].Fill(16);
            plane.Row(i)[8..].Fill(235);
        }
        Assert.AreEqual(0, WebPEncoder.Activity(plane, 0, 0));
    }

    [TestMethod]
    public void Empty_blocks_after_a_busy_prefix_have_stable_cost_across_partial_rows()
    {
        static int Size(int height)
        {
            using var image = Patterns.Make(256, height, 0);
            for (int i = 0; i < 128; i++)
            {
                var (column, row) = (i % 16, 2 * i);
                image.ColorPlanes[0].Row(row * 16)[column * 16 + 6]++;
                image.ColorPlanes[0].Row(i / 16 * 16 + 5)[i % 16 * 16 + 5] = 220;
            }
            var writer = new ArrayBufferWriter<byte>();
            WebPEncoder.EncodeLossy(image, 75, WebPEffort.Fast, writer, default);
            return writer.WrittenCount;
        }

        Assert.IsTrue(Math.Abs(Size(4081) - Size(4080)) <= 16);
    }

    [TestMethod]
    public void Empty_macroblocks_keep_skip_signalling_when_another_row_is_added()
    {
        using var header = new Partition();
        Span<byte> above = stackalloc byte[13], left = stackalloc byte[13];
        int before = 0;
        for (int i = 0; i < 340850; i++)
        {
            WebPEncoder.WriteModes(header, 0, 0, [], above, left, 2, true);
            if (i == 339999)
            {
                before = header.Length;
            }
        }
        Assert.IsFalse(WebPEncoder.LimitModes(before, 850));
        Assert.IsTrue(header.Length - before < 850);
        Assert.IsTrue(header.Length > 140000);
        Assert.IsTrue(header.Finish().Length < 1 << 19);
    }

    [TestMethod]
    public void Dc_fallback_fits_the_largest_frame()
    {
        Assert.IsFalse(WebPEncoder.LimitModes(0, 1024 * 1024));
        Assert.IsTrue(WebPEncoder.LimitModes(524000, 1024));
        using var header = new Partition();
        Span<byte> above = stackalloc byte[13], left = stackalloc byte[13];
        for (int i = 0; i < 1024 * 1024; i++)
        {
            WebPEncoder.WriteModes(header, 0, 0, [], above, left, 0, true);
        }
        Assert.IsTrue(header.Finish().Length < 1 << 19);
    }

    [TestMethod]
    public void Rejects_invalid_arguments_before_writing()
    {
        var writer = new ArrayBufferWriter<byte>();
        using var good = Patterns.Make(3, 3, 1);
        using var rgb = new PlanarImage(3, 3, ColorModel.Rgb, [new Plane(3, 3), new Plane(3, 3), new Plane(3, 3)]);
        using var alpha = new PlanarImage(3, 3, ColorModel.YCbCrVideoRange, [new Plane(3, 3), new Plane(2, 2), new Plane(2, 2)], new Plane(3, 3));
        using var wrongY = new PlanarImage(3, 3, ColorModel.YCbCrVideoRange, [new Plane(2, 3), new Plane(2, 2), new Plane(2, 2)]);
        using var wrongU = new PlanarImage(3, 3, ColorModel.YCbCrVideoRange, [new Plane(3, 3), new Plane(1, 2), new Plane(2, 2)]);
        using var wrongV = new PlanarImage(3, 3, ColorModel.YCbCrVideoRange, [new Plane(3, 3), new Plane(2, 2), new Plane(2, 1)]);
        using var wide = Patterns.Make(16384, 1, 0);
        using var tall = Patterns.Make(1, 16384, 0);
        foreach (var image in new[] { rgb, alpha, wrongY, wrongU, wrongV, wide, tall })
        {
            Assert.ThrowsExactly<ArgumentException>(() => WebPEncoder.EncodeLossy(image, 75, WebPEffort.Thorough, writer, default));
        }

        Assert.ThrowsExactly<ArgumentNullException>(() => WebPEncoder.EncodeLossy(null!, 75, WebPEffort.Thorough, writer, default));
        Assert.ThrowsExactly<ArgumentNullException>(() => WebPEncoder.EncodeLossy(good, 75, WebPEffort.Thorough, null!, default));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => WebPEncoder.EncodeLossy(good, -1, WebPEffort.Thorough, writer, default));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => WebPEncoder.EncodeLossy(good, 101, WebPEffort.Thorough, writer, default));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => WebPEncoder.EncodeLossy(good, 50, (WebPEffort)9, writer, default));
        Assert.ThrowsExactly<OperationCanceledException>(() => WebPEncoder.EncodeLossy(good, 75, WebPEffort.Thorough, writer, new CancellationToken(true)));
        Assert.AreEqual(0, writer.WrittenCount);
    }
}
