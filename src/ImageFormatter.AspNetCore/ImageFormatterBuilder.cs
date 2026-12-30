using Microsoft.Extensions.DependencyInjection;

namespace ImageFormatter.AspNetCore;

public sealed class ImageFormatterBuilder
{
    internal ImageFormatterBuilder(IServiceCollection services) => Services = services;

    public IServiceCollection Services { get; }

    /// <summary>The folder is absolute or relative to the content root and must exist when the application starts.
    /// Replaces the folder that a settings file gives for the same prefix.</summary>
    public ImageFormatterBuilder AddFolder(string prefix, string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        return AddSource(prefix, provider => new FolderImageSource(Settings.Folder(provider, folder)));
    }

    /// <summary>The caller keeps ownership of the source.</summary>
    public ImageFormatterBuilder AddSource(string prefix, IImageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return AddSource(prefix, _ => source);
    }

    /// <summary>Calls the factory once. The source is not disposed, unless the service provider owns it.</summary>
    public ImageFormatterBuilder AddSource(string prefix, Func<IServiceProvider, IImageSource> factory)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(factory);
        Services.AddSingleton(new Registration(prefix, factory));
        return this;
    }
}

internal sealed record Registration(string Prefix, Func<IServiceProvider, IImageSource> Factory);
