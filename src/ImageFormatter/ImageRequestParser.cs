using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace ImageFormatter;

/// <summary>Copies and validates settings at construction. One instance may serve concurrent requests.</summary>
internal sealed partial class ImageRequestParser
{
    private static readonly Dictionary<ImageParameters, string> Standard = new()
    {
        [ImageParameters.Preset] = "preset",
        [ImageParameters.Width] = "width",
        [ImageParameters.Height] = "height",
        [ImageParameters.MaxWidth] = "max-width",
        [ImageParameters.MaxHeight] = "max-height",
        [ImageParameters.Fit] = "fit",
        [ImageParameters.Enlarge] = "enlarge",
        [ImageParameters.Background] = "background",
        [ImageParameters.Format] = "format",
        [ImageParameters.Quality] = "quality",
        [ImageParameters.JpegQuality] = "jpeg-quality",
        [ImageParameters.WebPQuality] = "webp-quality",
        [ImageParameters.Lossless] = "lossless",
    };

    private readonly Dictionary<string, ImageParameters> _names = [];
    private readonly Dictionary<string, Values> _presets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ImageParameters _allowed;
    private readonly Values _defaults;
    private readonly int? _maxWidth;
    private readonly int? _maxHeight;

    /// <exception cref="ArgumentNullException">Options are null.</exception>
    /// <exception cref="ArgumentException">An option is invalid or ambiguous.</exception>
    public ImageRequestParser(ImageFormatterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.PreferCode();
        _maxWidth = CheckLimit(options.MaxOutputWidth, nameof(options.MaxOutputWidth));
        _maxHeight = CheckLimit(options.MaxOutputHeight, nameof(options.MaxOutputHeight));
        _allowed = options.AllowedParameters;
        if ((_allowed & ~ImageParameters.All) != 0)
        {
            throw new ArgumentException($"AllowedParameters contains undefined bits in '{_allowed}'.");
        }
        foreach (var (parameter, standard) in Standard)
        {
            if (!options.ParameterNames.ContainsKey(parameter))
            {
                _names.Add(Normalize(standard), parameter);
            }
        }
        foreach (var (parameter, name) in options.ParameterNames)
        {
            string entry = $"ParameterNames[{parameter}]";
            ImageFormatterOptions.ValidateParameter(parameter, entry);
            AddName(parameter, name, entry);
        }
        foreach (var (alias, parameter) in options.ParameterAliases)
        {
            string entry = $"ParameterAliases[{alias}]";
            ImageFormatterOptions.ValidateParameter(parameter, entry);
            AddName(parameter, alias, entry);
        }
        _defaults = ReadOptions(options.Defaults, "Defaults");
        foreach (var (name, values) in options.Presets)
        {
            if (name.Length == 0 || !_presets.TryAdd(name, ReadOptions(values, $"Presets[{name}]")))
            {
                throw new ArgumentException($"Empty or duplicate preset name '{name}'.");
            }
            if (_presets[name].IsEmpty)
            {
                throw new ArgumentException($"ImageFormatter:Presets:{name} must supply at least one parameter.");
            }
        }
    }

    private static int? CheckLimit(int? limit, string entry) =>
        limit is <= 0 ? throw new ArgumentException($"{entry} must be positive or null.") : limit;

    internal static string Normalize(string? name) =>
        name is null || !Ascii.IsValid(name) ? "" : name.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

    private void AddName(ImageParameters parameter, string name, string entry)
    {
        string key = Normalize(name);
        if (key is "" or "signature" || name.Any(char.IsControl))
        {
            throw new ArgumentException($"{entry} has invalid or duplicate name '{name}' for '{Standard[parameter]}'.");
        }
        if (!_names.TryAdd(key, parameter))
        {
            throw new ArgumentException($"{entry} name '{name}' conflicts between '{Standard[parameter]}' and '{Standard[_names[key]]}'.");
        }
    }

    private static Values ReadOptions(ImagePreset? settings, string entry)
    {
        if (settings is null)
        {
            throw new ArgumentException($"{entry} must contain a preset.");
        }
        Values values = new();
        Set(ImageParameters.Width, settings.Width is <= 0, settings.Width);
        Set(ImageParameters.Height, settings.Height is <= 0, settings.Height);
        Set(ImageParameters.MaxWidth, settings.MaxWidth is <= 0, settings.MaxWidth);
        Set(ImageParameters.MaxHeight, settings.MaxHeight is <= 0, settings.MaxHeight);
        Set(ImageParameters.Quality, settings.Quality is < 0 or > 100, settings.Quality);
        Set(ImageParameters.JpegQuality, settings.JpegQuality is < 0 or > 100, settings.JpegQuality);
        Set(ImageParameters.WebPQuality, settings.WebPQuality is < 0 or > 100, settings.WebPQuality);
        Set(ImageParameters.Fit, settings.Fit is { } fit && !Enum.IsDefined(fit), settings.Fit);
        Set(ImageParameters.Format, settings.Format is { } format && !Enum.IsDefined(format), settings.Format);
        Set(ImageParameters.Enlarge, false, settings.Enlarge);
        Set(ImageParameters.Lossless, false, settings.Lossless);
        if (settings.Background is { } background && !values.Add(ImageParameters.Background, background))
        {
            throw new ArgumentException($"{entry} has invalid background '{background}'.");
        }
        return values;

        void Set(ImageParameters name, bool invalid, object? value)
        {
            if (invalid)
            {
                throw new ArgumentException($"{entry} has invalid {Standard[name]} '{value}'.");
            }
            if (value != null)
            {
                values.Set(name, value);
            }
        }
    }

    /// <exception cref="ArgumentNullException">The decoded query is null.</exception>
    public bool TryParse(IEnumerable<KeyValuePair<string, string>> query,
        [NotNullWhen(true)] out ImageRequest? request, [NotNullWhen(false)] out RequestError? error)
    {
        ArgumentNullException.ThrowIfNull(query);
        request = null;
        Values overrides = new();
        Values? preset = null;
        foreach (var (name, value) in query)
        {
            if (string.IsNullOrEmpty(value) || !_names.TryGetValue(Normalize(name), out var parameter))
            {
                continue;
            }
            if ((_allowed & parameter) == 0)
            {
                error = new(RequestErrorKind.NotPermitted, $"Parameter '{Standard[parameter]}' is not permitted.");
                return false;
            }
            if (parameter == ImageParameters.Preset ? preset != null || !_presets.TryGetValue(value, out preset) : !overrides.Add(parameter, value))
            {
                error = new(RequestErrorKind.Invalid, $"Invalid or repeated '{Standard[parameter]}'.");
                return false;
            }
        }

        error = null;
        if (overrides.IsEmpty && preset is null)
        {
            request = new() { IsOriginal = true };
            return true;
        }

        object? Get(ImageParameters name) => overrides.Get(name) ?? preset?.Get(name) ?? _defaults.Get(name);
        request = new()
        {
            Width = (int?)Get(ImageParameters.Width),
            Height = (int?)Get(ImageParameters.Height),
            MaxWidth = (int?)Get(ImageParameters.MaxWidth),
            MaxHeight = (int?)Get(ImageParameters.MaxHeight),
            Fit = (ImageFit?)Get(ImageParameters.Fit) ?? ImageFit.Contain,
            Enlarge = (bool?)Get(ImageParameters.Enlarge) ?? false,
            Background = (RgbaColor?)Get(ImageParameters.Background),
            Format = (ImageFileFormat?)Get(ImageParameters.Format),
            JpegQuality = (int?)Get(ImageParameters.JpegQuality),
            WebPQuality = (int?)Get(ImageParameters.WebPQuality),
            Lossless = (bool?)Get(ImageParameters.Lossless) ?? false
        };
        return true;
    }

    private sealed class Values
    {
        private readonly Dictionary<ImageParameters, object> _values = [];
        internal bool IsEmpty => _values.Count == 0;

        internal object? Get(ImageParameters name) => _values.GetValueOrDefault(name)
            ?? (name is ImageParameters.JpegQuality or ImageParameters.WebPQuality ? _values.GetValueOrDefault(ImageParameters.Quality) : null);

        internal void Set(ImageParameters name, object value) => _values.Add(name, value);

        internal bool Add(ImageParameters name, string value)
        {
            object? parsed = name switch
            {
                ImageParameters.Background => CssColor.Parse(value),
                ImageParameters.Fit => Keyword(value) switch { "contain" => ImageFit.Contain, "inside" => ImageFit.Inside, _ => null },
                ImageParameters.Format => Keyword(value) switch
                {
                    "jpg" or "jpeg" => ImageFileFormat.Jpeg,
                    "webp" => ImageFileFormat.WebP,
                    "png" => ImageFileFormat.Png,
                    "gif" => ImageFileFormat.Gif,
                    _ => null
                },
                ImageParameters.Enlarge or ImageParameters.Lossless => Keyword(value) switch { "true" => true, "false" => false, _ => null },
                ImageParameters.Quality or ImageParameters.JpegQuality or ImageParameters.WebPQuality => Number(value, 0, 100),
                _ => Number(value, 1, int.MaxValue)
            };
            return parsed != null && _values.TryAdd(name, parsed);
        }

        private static string Keyword(string value) =>
            value.Length <= 7 && Ascii.IsValid(value) ? value.ToLowerInvariant() : "";

        private static int? Number(string value, int min, int max) =>
            !value.AsSpan().ContainsAnyExceptInRange('0', '9')
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            && number >= min && number <= max ? number : null;
    }
}
