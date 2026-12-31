namespace ImageFormatter;

public enum SignatureMode { Off, ExceptBarePreset, Always }
public enum UnsupportedFilePolicy { NotFound, NextMiddleware }
public enum FailedImagePolicy { Error, Original }

public sealed class PlaceholderOptions
{
    /// <summary>Return a drawn picture with status 404. False by default delegates missing images to the next middleware.</summary>
    public bool Enabled { get; set; }
    /// <summary>Western European text, initially Image Not Found. Empty hides the text.</summary>
    public string Text { get; set; } = "Image Not Found";
    /// <summary>Named or hex text colour, initially #666.</summary>
    public string TextColor { get; set; } = "666";
    /// <summary>Named or hex fill, including transparent. Initially #eee. The request can override it.</summary>
    public string Background { get; set; } = "eee";
    /// <summary>Natural width in pixels, initially 640. Generated sizes exceeding output limits give 400.</summary>
    public int Width { get; set; } = 640;
    /// <summary>Natural height in pixels, initially 480. Generated sizes exceeding output limits give 400.</summary>
    public int Height { get; set; } = 480;
}
