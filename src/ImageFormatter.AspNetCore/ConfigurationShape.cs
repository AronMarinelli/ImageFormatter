using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;

namespace ImageFormatter.AspNetCore;

[JsonSerializable(typeof(ImageFormatterOptions))]
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
internal sealed partial class OptionMetadata : JsonSerializerContext;

internal static class ConfigurationShape
{
    internal static void Bind(IConfiguration section, ImageFormatterOptions options)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Visit(section, typeof(ImageFormatterOptions), values);
        using var snapshot = new ConfigurationManager();
        snapshot.AddInMemoryCollection(values);
        IConfiguration root = section is IConfigurationSection named ? snapshot.GetSection(named.Path) : snapshot;
        root.Bind(options, binding => binding.ErrorOnUnknownConfiguration = true);
    }

    private static void Visit(IConfiguration section, Type type, Dictionary<string, string?> values, Type? owner = null)
    {
        var item = section as IConfigurationSection;
        var children = section.GetChildren().ToArray();
        var info = OptionMetadata.Default.GetTypeInfo(type) ?? throw new InvalidOperationException($"Unknown option type {type.Name}.");
        if (info.Kind == JsonTypeInfoKind.None)
        {
            var leaf = item!;
            string? value = leaf.Value;
            if (children.Length != 0 || string.IsNullOrWhiteSpace(value))
            {
                throw Invalid(leaf, "supply one nonempty value");
            }
            var underlying = Nullable.GetUnderlyingType(type);
            bool limit = underlying == typeof(TimeSpan) ||
                ((owner == typeof(ImageFormatterOptions) || owner == typeof(ImageCacheOptions)) && (underlying == typeof(int) || underlying == typeof(long)));
            bool policy = owner == typeof(ImageFormatterOptions) &&
                leaf.Key.Equals(nameof(ImageFormatterOptions.PassThroughContentSecurityPolicy), StringComparison.OrdinalIgnoreCase);
            if ((limit && value.Equals("unlimited", StringComparison.OrdinalIgnoreCase)) ||
                (policy && value.Equals("none", StringComparison.OrdinalIgnoreCase)))
            {
                values.Add(leaf.Path, null);
                return;
            }

            var scalar = underlying ?? type;
            if (scalar == typeof(TimeSpan) && !value.Contains(':'))
            {
                // The binder reads a plain number as days.
                throw Invalid(leaf, "use the form hours:minutes:seconds, such as 00:00:30");
            }
            if (scalar.IsEnum)
            {
                var names = Enum.GetNames(scalar);
                var parts = value.Split(',', StringSplitOptions.TrimEntries);
                if ((parts.Length > 1 && (scalar != typeof(ImageParameters) || owner != typeof(ImageFormatterOptions))) ||
                    parts.Any(part => !names.Contains(part, StringComparer.OrdinalIgnoreCase)))
                {
                    throw Invalid(leaf, "use named values for " + scalar.Name);
                }
            }
            values.Add(leaf.Path, value);
            return;
        }

        if (item?.Value != null)
        {
            throw Invalid(item, type.IsArray ? "supply an array" : "supply an object");
        }
        if (type.IsArray)
        {
            if (children.Length == 0)
            {
                throw Invalid(item!, "supply an array or omit this option");
            }
            for (int i = 0; i < children.Length; i++)
            {
                if (children[i].Key != i.ToString(CultureInfo.InvariantCulture))
                {
                    throw Invalid(item!, "supply an array with consecutive indices");
                }
                Visit(children[i], type.GetElementType()!, values);
            }
            return;
        }
        if (info.Kind == JsonTypeInfoKind.Dictionary)
        {
            var arguments = type.GetGenericArguments();
            // A provider stores an array as an object with the names 0, 1, 2 and so on.
            if (children.Length != 0 && children.Select((child, i) => child.Key == i.ToString(CultureInfo.InvariantCulture)).All(match => match))
            {
                throw Invalid(item!, "supply an object with named entries");
            }
            foreach (var child in children)
            {
                if (arguments[0].IsEnum && !Enum.GetNames(arguments[0]).Contains(child.Key, StringComparer.OrdinalIgnoreCase))
                {
                    throw Invalid(child, "use a named entry");
                }
                Visit(child, arguments[1], values);
            }
            return;
        }

        foreach (var child in children)
        {
            var property = info.Properties.FirstOrDefault(p => p.Name.Equals(child.Key, StringComparison.OrdinalIgnoreCase))
                ?? throw Invalid(child, "remove the unknown setting or correct its name");
            Visit(child, property.PropertyType, values, type);
        }
        if (children.Length == 0 && type == typeof(ImagePreset) && owner == null && item != null)
        {
            throw Invalid(item, "provide at least one preset parameter or omit this object");
        }
    }

    private static InvalidOperationException Invalid(IConfigurationSection section, string remedy) =>
        new($"Invalid {section.Path}. Please {remedy}.");
}
