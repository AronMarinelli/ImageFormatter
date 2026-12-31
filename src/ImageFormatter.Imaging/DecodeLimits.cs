namespace ImageFormatter.Imaging;

/// <summary>Limits source pixels, image working buffers in bytes, and scans per image.</summary>
/// <remarks>
/// MaximumWorkingBytes bounds the sum of simultaneously live decode buffers, including row and chunk
/// padding and both decoded and converted planes during RGB conversion. Object headers and bookkeeping are excluded.
/// Pixel and working buffer limits apply before image buffers are allocated. JPEG headers do not give
/// a scan count, so decoding stops at the first scan header beyond the limit. Buffers may already be in use.
/// </remarks>
internal readonly record struct DecodeLimits(long MaximumPixels, long MaximumWorkingBytes, int MaximumScans)
{
    /// <summary>A file that ends during or after its first scan gives a picture in which the missing part is grey.</summary>
    internal bool AllowTruncatedJpeg { get; init; }
}
