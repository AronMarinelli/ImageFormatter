using Microsoft.AspNetCore.Http;

namespace ImageFormatter.AspNetCore;

internal sealed class ImageCache(Settings settings) : IImageCache
{
    public Task<int> RemoveAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path[0] != '/' || settings.Find(new PathString(path)) is not var (prefix, rest))
        {
            throw new ArgumentException($"The path '{path}' is not below a registered prefix.", nameof(path));
        }
        if (path.Contains('?'))
        {
            throw new ArgumentException($"The path '{path}' contains a question mark. Supply the path of the original, without parameters.", nameof(path));
        }
        return ExpireAsync(() => settings.Cache.RemoveAsync(settings.Place(prefix, rest), cancellationToken));
    }

    public Task<int> ClearAsync(CancellationToken cancellationToken = default) =>
        ExpireAsync(() => settings.Cache.ClearAsync(cancellationToken));

    private async Task<int> ExpireAsync(Func<Task<int>> remove)
    {
        settings.Service.Expire();
        try
        {
            return await remove().ConfigureAwait(false);
        }
        finally
        {
            // A job that started in the meantime may have read a stored result just before it was removed.
            settings.Service.Expire();
        }
    }
}
