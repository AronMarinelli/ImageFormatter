namespace ImageFormatter;

public sealed class ImageCacheOptions
{
    /// <summary>Enabled by default. When false, no cache folder is created or accessed.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Parent of the application-specific cache directory, absolute or relative to the content root. Defaults to a directory
    /// of the current account, ImageFormatter-account, under the system temporary directory. Other accounts cannot read the default.</summary>
    public string Folder { get; set; } = DefaultFolder;
    /// <summary>Positive disk budget in bytes per application, initially 1 GiB. Entries above one tenth are skipped.</summary>
    public long MaxSizeBytes { get; set; } = 1L << 30;
    /// <summary>Free bytes to preserve after writing, initially 512 MiB. Zero disables the reserve.</summary>
    public long MinFreeSpaceBytes { get; set; } = 512L << 20;
    /// <summary>Minimum time since creation before eviction for space, initially one minute. Zero allows immediate eviction.</summary>
    public TimeSpan MinAge { get; set; } = TimeSpan.FromMinutes(1);
    /// <summary>Positive lifetime from creation, at least MinAge. Null (the default) disables expiry.</summary>
    public TimeSpan? MaxAge { get; set; }
    /// <summary>Maximum results writing or waiting to write, initially four. Excess results are served without storage. Null disables the limit.</summary>
    public int? MaxPendingWrites { get; set; } = 4;
    /// <summary>Pause after a storage failure, initially 30 seconds. Zero retries on the next request.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    // The temporary directory of Linux is shared, so a fixed name would belong to the first account that runs an application.
    internal static readonly string DefaultFolder = Path.GetFullPath("ImageFormatter-" + (OperatingSystem.IsWindows()
        ? Environment.UserName : CacheVolume.UserId().ToString(System.Globalization.CultureInfo.InvariantCulture)), Path.GetFullPath(Path.GetTempPath()));

    internal ImageCacheOptions Snapshot()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Folder, "Cache.Folder");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxSizeBytes, "Cache.MaxSizeBytes");
        ArgumentOutOfRangeException.ThrowIfNegative(MinFreeSpaceBytes, "Cache.MinFreeSpaceBytes");
        ArgumentOutOfRangeException.ThrowIfLessThan(MinAge, TimeSpan.Zero, "Cache.MinAge");
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryDelay, TimeSpan.Zero, "Cache.RetryDelay");
        if (MaxAge is { } age && (age <= TimeSpan.Zero || age < MinAge))
        {
            throw new ArgumentException("Expected a positive duration at least Cache.MinAge.", "Cache.MaxAge");
        }

        return (ImageCacheOptions)MemberwiseClone();
    }
}

/// <summary>Removes stored results from this instance’s cache folder. Processes with the same application name and folder
/// see the same removals. Other folders, browsers and downstream caches retain their copies.</summary>
public interface IImageCache
{
    /// <summary>Removes all variants of a decoded, rooted original path including the registered prefix,
    /// with original filename case. Strip query and fragment before decoding. A decoded # is a literal
    /// filename character, as in <c>/images/Blue sky#1.jpg</c>. A result that is being made meanwhile is not stored.</summary>
    /// <returns>The number of results removed. Zero when the cache is disabled.</returns>
    /// <exception cref="ArgumentException">The path is not below a registered prefix or contains a question mark.</exception>
    /// <exception cref="IOException">At least one result could not be removed.</exception>
    public Task<int> RemoveAsync(string path, CancellationToken cancellationToken = default);
    /// <summary>Removes all stored results for this application on this instance, regardless of age.</summary>
    /// <returns>The number of results removed. Zero when the cache is disabled.</returns>
    /// <exception cref="IOException">At least one result could not be removed.</exception>
    public Task<int> ClearAsync(CancellationToken cancellationToken = default);
}
