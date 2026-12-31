using ImageFormatter;
using ImageFormatter.AspNetCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

public static class ImageFormatterServiceCollectionExtensions
{
    /// <summary>Reads the section ImageFormatter of the configuration, then applies the code. Further calls add to the first.</summary>
    public static ImageFormatterBuilder AddImageFormatter(this IServiceCollection services,
        Action<ImageFormatterOptions>? configure = null) => Register(services, null, configure);

    /// <summary>Reads the given section, then applies the code.</summary>
    /// <exception cref="InvalidOperationException">An earlier call has chosen the section.</exception>
    public static ImageFormatterBuilder AddImageFormatter(this IServiceCollection services, IConfiguration section,
        Action<ImageFormatterOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(section);
        return Register(services, section, configure);
    }

    private static ImageFormatterBuilder Register(IServiceCollection services, IConfiguration? section,
        Action<ImageFormatterOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!services.Any(service => service.ServiceType == typeof(Settings)))
        {
            services.AddOptions<ImageFormatterOptions>().Configure<IConfiguration>((options, config) =>
            {
                ConfigurationShape.Bind(section ?? config.GetSection("ImageFormatter"), options);
                options.EndSettings();
            });
            services.AddSingleton(provider =>
            {
                var options = provider.GetRequiredService<IOptions<ImageFormatterOptions>>().Value;
                try
                {
                    return new Settings(provider, options);
                }
                catch (ArgumentException error)
                {
                    throw new InvalidOperationException("Invalid ImageFormatter options. " + error.Message, error);
                }
            });
            services.AddSingleton<IImageCache, ImageCache>();
        }
        else if (section != null)
        {
            throw new InvalidOperationException("AddImageFormatter was called before. Supply the settings section in the first call.");
        }
        if (configure != null)
        {
            services.Configure(configure);
        }
        return new(services);
    }
}
