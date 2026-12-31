namespace ImageFormatter;

/// <summary>For nullable limits, use null in code or the string "unlimited" in configuration.
/// Omit a setting to keep its default. JSON null and empty objects are rejected for scalar settings.</summary>
public sealed class ImageFormatterOptions
{
    /// <summary>Maximum original bytes for processing, initially 32 MiB. Null disables the limit.
    /// Excess or an unknown length reaching this ceiling gives 422. Bare originals and files of PassThroughTypes stream without limits.</summary>
    public long? MaxSourceBytes { get; set; } = 32L << 20;
    /// <summary>Maximum pixels of the original for processing, per frame, initially 64 million. Null disables the limit. Excess gives 422.</summary>
    public long? MaxSourcePixels { get; set; } = 64_000_000;
    /// <summary>Maximum pixels across all frames of an animated result, initially 256 million. Counts the larger of source and
    /// result for each frame. Null disables the limit. Excess gives 422.</summary>
    public long? MaxAnimationPixels { get; set; } = 256_000_000;
    /// <summary>Working bytes per stage of a job, initially 400 MiB. Lossless WebP needs 96 per pixel of the result.
    /// Null disables the limit. Excess gives 422.</summary>
    public long? MaxWorkingBytes { get; set; } = 400L << 20;
    /// <summary>Working bytes of all jobs together, including the originals they hold. Null (the default) sets no limit. A job that does not
    /// fit waits, while smaller ones go ahead for a time. One that is larger than the whole amount runs alone. The amounts are estimates
    /// from the header of the original. .NET keeps more memory than the jobs need.</summary>
    public long? MaxTotalWorkingBytes { get; set; }
    /// <summary>Maximum JPEG scans per decode, initially 128. Null disables the limit. Excess gives 422.</summary>
    public int? MaxJpegScans { get; set; } = 128;
    /// <summary>Maximum frames of an animated result, initially 1000. Null disables the limit. Excess gives 422.</summary>
    public int? MaxAnimationFrames { get; set; } = 1000;
    /// <summary>Maximum expanded bytes of an embedded colour profile, initially 4 MiB. Null disables the limit. A larger profile is ignored.</summary>
    public int? MaxProfileBytes { get; set; } = 4 << 20;
    /// <summary>Concurrent reads for processing from each source, initially four. Excess reads wait. Null disables the limit.</summary>
    public int? MaxParallelReads { get; set; } = 4;
    /// <summary>Concurrent resizes and placeholder drawings, initially the logical processor count. Additional jobs wait. Null disables the limit.</summary>
    public int? MaxParallelResizes { get; set; } = Environment.ProcessorCount;
    /// <summary>Fast by default. Thorough makes slightly smaller files and takes longer.</summary>
    public EncodingEffort Effort { get; set; } = EncodingEffort.Fast;
    /// <summary>Imitate colours missing from a GIF palette with patterns. True by default.</summary>
    public bool GifDithering { get; set; } = true;
    /// <summary>Alpha from 1 to 255 at which a GIF pixel becomes visible, initially 128.</summary>
    public byte GifAlphaThreshold { get; set; } = 128;
    /// <summary>Show what is present of a JPEG that is cut off in its picture data, with the missing part in grey. False by default,
    /// which gives 422. Results are cached, so leave this off when an original can be read before its upload ends.</summary>
    public bool AllowTruncatedJpeg { get; set; }
    /// <summary>Cache-Control for successful pictures and 304 responses. Null (the default) omits it.</summary>
    public string? CacheControl { get; set; }
    /// <summary>True by default. False refuses an address without parameters with 403, so that the metadata of originals is not
    /// published. The picture itself can still be requested at full size, unless AllowedParameters or Signatures prevent that.
    /// Files of PassThroughTypes are still sent. Not possible together with FailedImages set to Original.</summary>
    public bool AllowOriginals { get; set; } = true;
    /// <summary>Files that are not JPEG, PNG, GIF or WebP give 404 by default, also without parameters.
    /// NextMiddleware leaves them to the rest of the application, such as UseStaticFiles.</summary>
    public UnsupportedFilePolicy UnsupportedFiles { get; set; }
    /// <summary>Images that are damaged, exceed a limit or need more than MaxWorkingBytes give 422 by default. Original sends the
    /// original unchanged instead, whatever its size, with its metadata and with no-cache next to a no-store or private of CacheControl.</summary>
    public FailedImagePolicy FailedImages { get; set; }
    /// <summary>Extensions such as .svg or svg, mapped to the content type of files that are not JPEG, PNG, GIF or WebP. Such a file is
    /// streamed unchanged from its source, also when the address has parameters. Takes precedence over UnsupportedFiles. Initially empty.</summary>
    public IDictionary<string, string> PassThroughTypes { get; } = new Dictionary<string, string>(new ExtensionComparer());
    /// <summary>Content-Security-Policy for files of PassThroughTypes. Null omits it. Initially allows inline styles only and blocks scripts,
    /// because a browser that opens an SVG directly runs the scripts in it. A directive that is unknown to a browser is an error at start.</summary>
    public string? PassThroughContentSecurityPolicy { get; set; } = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    /// <summary>Rooted local replacement path without a query. Null (the default) skips redirection.</summary>
    public string? MissingImagePath { get; set; }
    /// <summary>Optional 404 picture used when no replacement is available. Disabled by default.</summary>
    public PlaceholderOptions Placeholder { get; } = new();
    /// <summary>Off by default. Missing required or invalid signatures give 403. ExceptBarePreset permits a single preset pair.</summary>
    public SignatureMode Signatures { get; set; }
    /// <summary>Base64 keys of at least 32 bytes each. Initially empty. The first signs redirects and all verify.</summary>
    public string[] SigningKeys { get; set; } = [];
    /// <summary>Rooted URL prefixes mapped to absolute or content-root-relative directories. Initially empty.</summary>
    public IDictionary<string, string> Folders { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Local disk cache, enabled by default. Storage failures do not fail a response.</summary>
    public ImageCacheOptions Cache { get; } = new();

    /// <summary>Maximum generated width in pixels, initially 4096. Null disables the host limit. Excess gives 400,
    /// or 422 when no such size was asked for and the original is the cause.</summary>
    public int? MaxOutputWidth { get; set; } = 4096;

    /// <summary>Maximum generated height in pixels, initially 4096. Null disables the host limit. Excess gives 400,
    /// or 422 when no such size was asked for and the original is the cause.</summary>
    public int? MaxOutputHeight { get; set; } = 4096;

    /// <summary>Fallback settings for requests that supply at least one value.</summary>
    public ImagePreset Defaults { get; } = new();

    /// <summary>Initially empty. Each preset must supply a parameter. Names ignore case and JSON names cannot contain colon.</summary>
    public IDictionary<string, ImagePreset> Presets { get; } = new Dictionary<string, ImagePreset>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Defaults to All. Disallowed parameters give 403. Use comma-separated names in a settings file.</summary>
    public ImageParameters AllowedParameters { get; set; } = ImageParameters.All;

    /// <summary>Initially empty. Additional ASCII query names mapped to individual parameters.</summary>
    public IDictionary<string, ImageParameters> ParameterAliases { get; } = new Dictionary<string, ImageParameters>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Initially empty. Individual parameters mapped to replacement ASCII query names.</summary>
    public IDictionary<ImageParameters, string> ParameterNames { get; } = new Dictionary<ImageParameters, string>();

    /// <summary>Replaces an equal alias, such as one from a settings file.</summary>
    /// <exception cref="ArgumentException">The parameter is not a single known flag.</exception>
    /// <exception cref="ArgumentNullException">The alias is null.</exception>
    public void AddAlias(ImageParameters parameter, string alias)
    {
        ValidateParameter(parameter, nameof(parameter));
        ArgumentNullException.ThrowIfNull(alias);
        ParameterAliases[alias] = parameter;
    }

    /// <summary>Overrides an earlier replacement, such as one from a settings file.</summary>
    /// <exception cref="ArgumentException">The parameter is not a single known flag.</exception>
    /// <exception cref="ArgumentNullException">The name is null.</exception>
    public void ReplaceName(ImageParameters parameter, string name)
    {
        ValidateParameter(parameter, nameof(parameter));
        ArgumentNullException.ThrowIfNull(name);
        ParameterNames[parameter] = name;
    }

    private Dictionary<string, ImageParameters> _aliasesOfSettings = [];
    private Dictionary<ImageParameters, string> _namesOfSettings = [];

    /// <summary>What is present now comes from the settings file.</summary>
    internal void EndSettings()
    {
        _aliasesOfSettings = new(ParameterAliases);
        _namesOfSettings = new(ParameterNames);
    }

    /// <summary>Removes aliases and names of the settings file that the code uses for something else. A name that the code itself uses
    /// twice stays, and is an error.</summary>
    internal void PreferCode()
    {
        var aliases = ParameterAliases.ToLookup(entry => _aliasesOfSettings.TryGetValue(entry.Key, out var before) && before == entry.Value);
        var names = ParameterNames.ToLookup(entry => _namesOfSettings.TryGetValue(entry.Key, out string? before) && before == entry.Value);
        HashSet<string> code = [.. aliases[false].Select(entry => entry.Key).Concat(names[false].Select(entry => entry.Value)).Select(ImageRequestParser.Normalize)];
        foreach (var (alias, _) in aliases[true].Where(entry => code.Contains(ImageRequestParser.Normalize(entry.Key))))
        {
            ParameterAliases.Remove(alias);
        }
        foreach (var (parameter, _) in names[true].Where(entry => code.Contains(ImageRequestParser.Normalize(entry.Value))))
        {
            ParameterNames.Remove(parameter);
        }
    }

    /// <summary>The period is optional, so a setting with it and code without it are the same entry.</summary>
    private sealed class ExtensionComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) => Name(x).Equals(Name(y), StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(string obj) => string.GetHashCode(Name(obj), StringComparison.OrdinalIgnoreCase);
        private static ReadOnlySpan<char> Name(string? extension) => extension is ['.', ..] ? extension.AsSpan(1) : extension;
    }

    internal static void ValidateParameter(ImageParameters parameter, string entry)
    {
        if ((parameter & ~ImageParameters.All) != 0 || !int.IsPow2((int)parameter))
        {
            throw new ArgumentException($"Expected one known parameter, got '{parameter}'.", entry);
        }
    }
}

[Flags]
public enum ImageParameters
{
    None = 0,
    Preset = 1 << 0,
    Width = 1 << 1,
    Height = 1 << 2,
    MaxWidth = 1 << 3,
    MaxHeight = 1 << 4,
    Fit = 1 << 5,
    Enlarge = 1 << 6,
    Background = 1 << 7,
    Format = 1 << 8,
    Quality = 1 << 9,
    JpegQuality = 1 << 10,
    WebPQuality = 1 << 11,
    Lossless = 1 << 12,
    All = Preset | Width | Height | MaxWidth | MaxHeight | Fit | Enlarge | Background |
        Format | Quality | JpegQuality | WebPQuality | Lossless
}

/// <summary>Null values inherit from defaults, then from the source or encoder where applicable.</summary>
public sealed class ImagePreset
{
    /// <summary>Positive target width in pixels. Alone it determines height by aspect ratio.</summary>
    public int? Width { get; set; }
    /// <summary>Positive target height in pixels. Alone it determines width by aspect ratio.</summary>
    public int? Height { get; set; }
    /// <summary>Positive upper bound in pixels, otherwise unbounded by this preset.</summary>
    public int? MaxWidth { get; set; }
    /// <summary>Positive upper bound in pixels, otherwise unbounded by this preset.</summary>
    public int? MaxHeight { get; set; }
    /// <summary>Defaults to Contain.</summary>
    public ImageFit? Fit { get; set; }
    /// <summary>Defaults to false.</summary>
    public bool? Enlarge { get; set; }
    /// <summary>CSS name or RGB, RRGGBB or RRGGBBAA hex with optional #. Defaults to transparent, white for JPEG.</summary>
    public string? Background { get; set; }
    /// <summary>Defaults to the source format.</summary>
    public ImageFileFormat? Format { get; set; }
    /// <summary>Lossy quality from 0 to 100 inclusive. Defaults to the encoder setting.</summary>
    public int? Quality { get; set; }
    /// <summary>JPEG quality from 0 to 100 inclusive. Overrides Quality at this level. Encoder default is 75.</summary>
    public int? JpegQuality { get; set; }
    /// <summary>WebP quality from 0 to 100 inclusive. Overrides Quality at this level. Encoder default is 75.</summary>
    public int? WebPQuality { get; set; }
    /// <summary>Lossless WebP encoding. Defaults to false.</summary>
    public bool? Lossless { get; set; }
}

// The configuration binder combines comma-separated enum names with bitwise OR.
// Distinct bits keep combinations and zero outside the defined values of both enums.
public enum ImageFileFormat { Jpeg = 1, Png = 2, Gif = 4, WebP = 8 }
public enum EncodingEffort { Fast = 1, Thorough = 2 }
public enum ImageFit { Contain = 1, Inside = 2 }
/// <summary>Original means that the request is valid, but not for an original of this size.</summary>
internal enum RequestErrorKind { Invalid, NotPermitted, Original }
internal sealed record RequestError(RequestErrorKind Kind, string Message);
