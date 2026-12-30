using System.Buffers;

namespace ImageFormatter.Imaging.Tests;

[TestClass]
public sealed class PlaneTests
{
    [TestMethod]
    [DataRow(1, 64)]
    [DataRow(64, 64)]
    [DataRow(65, 128)]
    public void Stride_is_padded_to_the_alignment(int width, int expectedStride)
    {
        using var plane = new Plane(width, 3);

        Assert.AreEqual(expectedStride, plane.Stride);
        Assert.AreEqual(width, plane.Row(2).Length);
        Assert.AreEqual(expectedStride, plane.PaddedRow(2).Length);
    }

    [TestMethod]
    public void Pooled_memory_from_an_earlier_image_is_not_visible()
    {
        var dirty = ArrayPool<byte>.Shared.Rent(64 * 64);
        dirty.AsSpan().Fill(0xAB);
        ArrayPool<byte>.Shared.Return(dirty);

        using var plane = new Plane(64, 64);

        for (var y = 0; y < plane.Height; y++)
        {
            Assert.IsFalse(plane.PaddedRow(y).ContainsAnyExcept((byte)0));
        }
    }

    [TestMethod]
    public void Reused_chunks_are_cleared_across_strides_and_rows_do_not_overlap()
    {
        using (var dirty = new Plane(1024, 127))
        {
            for (int y = 0; y < dirty.Height; y++)
            {
                dirty.PaddedRow(y).Fill(0xAB);
            }
        }

        using var plane = new Plane(512, 253);
        for (int y = 0; y < plane.Height; y++)
        {
            Assert.IsFalse(plane.PaddedRow(y).ContainsAnyExcept((byte)0));
            plane.Row(y).Fill((byte)y);
        }
        for (int y = 0; y < plane.Height; y++)
        {
            Assert.IsFalse(plane.Row(y).ContainsAnyExcept((byte)y));
        }
    }

    [TestMethod]
    public void Idle_chunks_expire_while_recently_used_ones_survive()
    {
        var pool = new ImageChunkPool();
        var idle = pool.Rent();
        var active = pool.Rent();
        active.AsSpan().Fill(0xAB);
        pool.Return([idle, active]);
        pool.Trim();
        var reused = pool.Rent();
        Assert.AreSame(active, reused);
        Assert.IsFalse(reused.AsSpan().ContainsAnyExcept((byte)0));
        pool.Return([reused]);
        pool.Trim();
        Assert.AreSame(active, pool.Rent());
        Assert.AreNotSame(idle, pool.Rent());
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, 0)]
    [DataRow(-1, 1)]
    public void Empty_dimensions_are_rejected(int width, int height) =>
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Plane(width, height));

    [TestMethod]
    public void Dimensions_that_overflow_are_rejected() =>
        Assert.ThrowsExactly<OverflowException>(() => new Plane(int.MaxValue, 2));

    [TestMethod]
    [DataRow(-1)]
    [DataRow(4)]
    public void Rows_outside_the_plane_are_rejected(int y)
    {
        using var plane = new Plane(8, 4);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => { plane.Row(y); });
    }

    [TestMethod]
    public void A_disposed_plane_cannot_be_read()
    {
        var plane = new Plane(8, 4);
        plane.Dispose();
        plane.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => { plane.Row(0); });
    }
}
