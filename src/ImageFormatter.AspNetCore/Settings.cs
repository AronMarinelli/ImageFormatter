using System.Text;
using ImageFormatter.Signing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace ImageFormatter.AspNetCore;

internal sealed partial class Settings : IDisposable
{
    internal ImageFormatterOptions Options { get; }
    internal ImageRequestParser Parser { get; }
    internal ImageUrlSigner? Signer { get; }
    internal DiskCache Cache { get; }
    internal ImageService Service { get; }
    internal Conversion Conversion { get; }
    internal string EncoderKey { get; }
    /// <summary>For an original in place of a failed image: not longer or more widely stored than the host allows for the image itself.</summary>
    internal string FailedCacheControl { get; }
    internal Dictionary<string, IImageSource> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly (PathString Path, string Prefix)[] _prefixes;
    private readonly string _contentRoot;
    private readonly ILogger _log;
    private readonly HashSet<(string Original, Failure Failure)> _reported = [];
    private readonly Lock _sync = new();
    private readonly HashSet<string> _presetNames = [];

    internal bool IsPreset(string name) => _presetNames.Contains(ImageRequestParser.Normalize(name));

    internal Settings(IServiceProvider provider, ImageFormatterOptions options)
    {
        Options = options;
        _log = provider.GetRequiredService<ILogger<Settings>>();
        Validate(options);
        var control = options.CacheControl == null ? new() : CacheControlHeaderValue.Parse(options.CacheControl);
        FailedCacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = control.NoStore, Private = control.Private }.ToString();
        Parser = new(options);
        _presetNames.Add(ImageRequestParser.Normalize(options.ParameterNames.TryGetValue(ImageParameters.Preset, out var preset) ? preset : "preset"));
        foreach (var (alias, parameter) in options.ParameterAliases)
        {
            if (parameter == ImageParameters.Preset)
            {
                _presetNames.Add(ImageRequestParser.Normalize(alias));
            }
        }
        if (options.Signatures != SignatureMode.Off || options.SigningKeys is not { Length: 0 })
        {
            try
            {
                Signer = ImageUrlSigner.FromBase64(options.SigningKeys!);
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException("SigningKeys must contain Base64 keys of at least 32 bytes each.");
            }
        }

        foreach (var registration in provider.GetServices<Registration>())
        {
            Add(registration.Prefix, () => registration.Factory(provider));
        }
        foreach (var (prefix, folder) in options.Folders.Where(entry => !Sources.ContainsKey(entry.Key)))
        {
            Add(prefix, () => new FolderImageSource(Folder(provider, folder)));
        }
        _prefixes = [.. Sources.Keys.OrderByDescending(p => p.Length).Select(p => (new PathString(p), p))];
        var host = provider.GetRequiredService<IHostEnvironment>();
        _contentRoot = host.ContentRootPath;
        var cache = options.Cache.Snapshot();
        cache.Folder = Path.GetFullPath(cache.Folder, _contentRoot);
        Cache = new(cache, host.ApplicationName, TimeProvider.System, ex => Storage(_log, ex));
        Conversion = new(options);
        EncoderKey = FormattableString.Invariant($":{options.Effort}:{options.GifDithering}:{options.GifAlphaThreshold}:{options.MaxProfileBytes}{(options.AllowTruncatedJpeg ? ":truncated" : "")}");
        Service = new(options, Parser, new ResultStorage(Cache), Conversion,
            (key, picture, elapsed) => Made(_log, key.Result, picture.Format!.Value, picture.Bytes!.Length, elapsed.TotalMilliseconds),
            () => Backlog(_log), provider.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
    }

    public void Dispose()
    {
        Service.Dispose();
        Cache.Dispose();
    }

    /// <summary>The longest registered prefix that contains the path, and the rest of the path.</summary>
    internal (string Prefix, string Path)? Find(PathString path)
    {
        foreach (var (prefix, name) in _prefixes)
        {
            if (path.StartsWithSegments(prefix, out var rest))
            {
                return (name, rest.HasValue ? rest.Value[1..] : "");
            }
        }
        return null;
    }

    /// <summary>Identifies an original in the cache. An application that moves a prefix to other originals gets other keys.</summary>
    internal string Place(string prefix, string rest)
    {
        var source = Sources[prefix];
        string identity = source.Identity ?? _contentRoot;
        return FormattableString.Invariant(
            $"{identity.Length}:{identity}{prefix}/{(source is FolderImageSource ? FolderImageSource.Canonical(rest) : rest)}");
    }

    internal void Warn(CacheKey key, string? path, Failure failure)
    {
        lock (_sync)
        {
            if (_reported.Count == 4096)
            {
                _reported.Clear();
            }
            if (!_reported.Add((key.Original, failure)))
            {
                return;
            }
            switch (failure)
            {
                case Failure.Memory:
                    TooLarge(_log, path);
                    break;
                case Failure.Limit:
                    OverLimit(_log, path);
                    break;
                default:
                    Damaged(_log, path);
                    break;
            }
        }
    }

    [LoggerMessage(1, LogLevel.Debug, "Created {Key} as {Format}, {Bytes} bytes in {Milliseconds} ms")]
    private static partial void Made(ILogger logger, string key, ImageFileFormat format, int bytes, double milliseconds);

    [LoggerMessage(2, LogLevel.Warning, "Image cache unavailable")]
    private static partial void Storage(ILogger logger, Exception exception);

    internal void SourceFailed(PathString path, Exception exception) => SourceFailed(_log, path, exception);

    [LoggerMessage(5, LogLevel.Error, "Image source failed for {Path}")]
    private static partial void SourceFailed(ILogger logger, string? path, Exception exception);

    [LoggerMessage(4, LogLevel.Warning, "Image cache write queue full. Serving additional pictures without storage.")]
    private static partial void Backlog(ILogger logger);

    [LoggerMessage(3, LogLevel.Warning, "{Path} is damaged")]
    private static partial void Damaged(ILogger logger, string? path);

    [LoggerMessage(6, LogLevel.Warning, "{Path} needs more working memory than MaxWorkingBytes or .NET allows")]
    private static partial void TooLarge(ILogger logger, string? path);

    [LoggerMessage(7, LogLevel.Warning, "{Path} exceeds a limit, so the original is sent")]
    private static partial void OverLimit(ILogger logger, string? path);

    internal static string Folder(IServiceProvider provider, string folder)
    {
        Require(!string.IsNullOrWhiteSpace(folder), "Folders", "supply an existing directory");
        return Path.GetFullPath(folder, provider.GetRequiredService<IHostEnvironment>().ContentRootPath);
    }

    private void Add(string prefix, Func<IImageSource?> create)
    {
        if (!ValidPath(prefix))
        {
            throw new InvalidOperationException($"Invalid prefix '{prefix}'. Please use a path such as /images, without a slash at the end.");
        }
        if (Sources.ContainsKey(prefix))
        {
            throw new InvalidOperationException($"The prefix '{prefix}' is registered twice.");
        }
        try
        {
            Sources.Add(prefix, create() ?? throw new InvalidOperationException("The factory returned null."));
        }
        catch (ArgumentException error)
        {
            throw new InvalidOperationException($"Invalid source for the prefix '{prefix}'. {error.Message}", error);
        }
    }

    private static bool ValidPath(string? path) => path is { Length: > 1 } && path[0] == '/' &&
        !path.Contains('?') && !path.Contains('#') && path[1..].Split('/').All(FolderImageSource.ValidSegment);

    private static void Require(bool condition, string name, string remedy)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Invalid ImageFormatter:{name.Replace('.', ':')}. Please {remedy}.");
        }
    }

    // Content Security Policy Level 3 sections 6.1 to 6.6, and Trusted Types.
    private static readonly HashSet<string> Directives = new(StringComparer.OrdinalIgnoreCase)
    {
        "base-uri", "block-all-mixed-content", "child-src", "connect-src", "default-src", "font-src", "form-action", "frame-ancestors",
        "frame-src", "img-src", "manifest-src", "media-src", "object-src", "report-to", "report-uri", "require-trusted-types-for",
        "sandbox", "script-src", "script-src-attr", "script-src-elem", "style-src", "style-src-attr", "style-src-elem",
        "trusted-types", "upgrade-insecure-requests", "webrtc", "worker-src"
    };

    private static bool IsHeader(string value) => Ascii.IsValid(value) && !value.Any(char.IsControl);

    private static void Validate(ImageFormatterOptions o)
    {
        const string positive = "use a positive value, or null in code and \"unlimited\" in a settings file";
        Require(o.MaxParallelReads is not <= 0, nameof(o.MaxParallelReads), positive);
        Require(o.MaxParallelResizes is not <= 0, nameof(o.MaxParallelResizes), positive);
        Require(o.MaxSourceBytes is not <= 0, nameof(o.MaxSourceBytes), positive);
        Require(o.MaxSourcePixels is not <= 0, nameof(o.MaxSourcePixels), positive);
        Require(o.MaxWorkingBytes is not <= 0, nameof(o.MaxWorkingBytes), positive);
        Require(o.MaxTotalWorkingBytes is not <= 0, nameof(o.MaxTotalWorkingBytes), positive);
        Require(o.MaxJpegScans is not <= 0, nameof(o.MaxJpegScans), positive);
        Require(o.MaxAnimationFrames is not <= 0, nameof(o.MaxAnimationFrames), positive);
        Require(o.MaxAnimationPixels is not <= 0, nameof(o.MaxAnimationPixels), positive);
        Require(o.MaxProfileBytes is not <= 0, nameof(o.MaxProfileBytes), positive);
        Require(Enum.IsDefined(o.Effort), nameof(o.Effort), "use Fast or Thorough");
        Require(o.GifAlphaThreshold > 0, nameof(o.GifAlphaThreshold), "use a value from 1 to 255");
        Require(o.Cache.MaxPendingWrites is not <= 0, "Cache.MaxPendingWrites", positive);
        Require(Enum.IsDefined(o.UnsupportedFiles), nameof(o.UnsupportedFiles), "use NotFound or NextMiddleware");
        Require(Enum.IsDefined(o.FailedImages), nameof(o.FailedImages), "use Error or Original");
        Require(o.AllowOriginals || o.FailedImages != FailedImagePolicy.Original, nameof(o.FailedImages), "use Error, or allow originals with AllowOriginals");
        foreach (var (name, type) in o.PassThroughTypes)
        {
            string extension = name.StartsWith('.') ? name : "." + name;
            Require(extension.Length != 1 && Path.GetExtension("a" + extension) == extension && FolderImageSource.ValidSegment("a" + extension) &&
                type != null && IsHeader(type) && !type.Contains('*') && MediaTypeHeaderValue.TryParse(type, out _),
                nameof(o.PassThroughTypes), $"correct '{name}'. An entry has the form \".svg\": \"image/svg+xml\"");
        }
        if (o.PassThroughContentSecurityPolicy is { } policy)
        {
            // A comma separates two policies in one header.
            var directives = policy.Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            Require(IsHeader(policy) && directives.Length != 0, nameof(o.PassThroughContentSecurityPolicy),
                "use a valid Content-Security-Policy, or null in code and \"none\" in a settings file");
            // A browser ignores an unknown directive without a warning, and scripts then run.
            string? unknown = directives.Select(directive => directive.Split(' ')[0]).FirstOrDefault(name => !Directives.Contains(name));
            Require(unknown == null,
                nameof(o.PassThroughContentSecurityPolicy), $"correct '{unknown}', which browsers do not know. " +
                "Use null in code or \"none\" in a settings file to send no policy");
        }
        Require(Enum.IsDefined(o.Signatures), nameof(o.Signatures), "use Off, ExceptBarePreset or Always");
        Require(o.CacheControl == null || (IsHeader(o.CacheControl)
            && CacheControlHeaderValue.TryParse(o.CacheControl, out _)), nameof(o.CacheControl), "use a valid Cache-Control value");
        Require(o.MissingImagePath == null || ValidPath(o.MissingImagePath), nameof(o.MissingImagePath), "use a rooted local path without a query");
        var p = o.Placeholder;
        Require(p.Width > 0 && p.Height > 0, "Placeholder.Width and Placeholder.Height", "use positive pixel counts");
        Require(p.Background != null && CssColor.Parse(p.Background) != null, "Placeholder.Background", "use a colour name or hex");
        Require(p.TextColor != null && CssColor.Parse(p.TextColor) != null, "Placeholder.TextColor", "use a colour name or hex");
        try
        {
            Conversion.ValidateText(p.Text);
        }
        catch (ArgumentException error)
        {
            throw new InvalidOperationException("Invalid Placeholder.Text. " + error.Message, error);
        }
    }
}
