namespace ImageFormatter.Imaging.Tests;

[TestClass]
public sealed class PlanarImageTests
{
    [TestMethod]
    public void Subsampled_chroma_planes_are_accepted()
    {
        using var image = new PlanarImage(5, 3, ColorModel.YCbCrFullRange, [new Plane(5, 3), new Plane(3, 2), new Plane(3, 2)]);

        Assert.AreEqual(3, image.ColorPlanes.Length);
    }

    [TestMethod]
    public void A_plane_count_that_does_not_match_the_color_model_is_rejected()
    {
        using var plane = new Plane(4, 4);

        Assert.ThrowsExactly<ArgumentException>(() => new PlanarImage(4, 4, ColorModel.Rgb, [plane]));
    }

    [TestMethod]
    public void Planes_are_covered_completely_unless_stated_otherwise()
    {
        using var image = new PlanarImage(5, 3, ColorModel.Gray, [new Plane(5, 3)]);

        Assert.AreEqual(new PlaneExtent(5, 3), image.ColorExtents[0]);
    }

    [TestMethod]
    [DataRow(50.5, 2.0, true)]
    [DataRow(51.0, 2.0, true)]
    [DataRow(50.0, 2.0, false)]
    [DataRow(51.5, 2.0, false)]
    [DataRow(51.0, 1.0, false)]
    [DataRow(51.0, 2.5, false)]
    [DataRow(double.NaN, 2.0, false)]
    public void An_extent_must_end_within_the_last_row_and_column(double width, double height, bool valid)
    {
        using var plane = new Plane(51, 2);
        PlanarImage Create() => new(51, 2, ColorModel.Gray, [plane], colorExtents: [new PlaneExtent(width, height)]);

        if (valid)
        {
            Assert.AreEqual(width, Create().ColorExtents[0].Width);
        }
        else
        {
            Assert.ThrowsExactly<ArgumentException>(Create);
        }
    }

    [TestMethod]
    public void A_missing_plane_is_rejected() =>
        Assert.ThrowsExactly<ArgumentNullException>(() => new PlanarImage(1, 1, ColorModel.Gray, [null!]));

    [TestMethod]
    public void Later_changes_to_the_arguments_have_no_effect()
    {
        PlaneExtent[] extents = [new(3.5, 2)];
        using var image = new PlanarImage(4, 2, ColorModel.Gray, [new Plane(4, 2)], colorExtents: extents);

        extents[0] = new PlaneExtent(100, 100);

        Assert.AreEqual(new PlaneExtent(3.5, 2), image.ColorExtents[0]);
    }

    [TestMethod]
    public void An_alpha_plane_of_another_size_is_rejected()
    {
        using var gray = new Plane(4, 4);
        using var alpha = new Plane(2, 2);

        Assert.ThrowsExactly<ArgumentException>(() => new PlanarImage(4, 4, ColorModel.Gray, [gray], alpha));
    }
}
