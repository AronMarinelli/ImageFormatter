namespace ImageFormatter.Imaging;

internal enum ImageProblem { Damage, Limit, Memory }

/// <summary>
/// The only exception a decoder throws for bad input, so that a host can map it to a client error without hiding defects.
/// </summary>
internal sealed class InvalidImageException : Exception
{
    public InvalidImageException(string message)
        : base(message)
    {
    }

    public InvalidImageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal ImageProblem Problem { get; private init; }

    internal static void RequireLimit(bool within)
    {
        if (!within) { throw new InvalidImageException("The image exceeds a limit.") { Problem = ImageProblem.Limit }; }
    }

    internal static void RequireMemory(bool fits)
    {
        if (!fits) { throw new InvalidImageException("The image needs more working memory than allowed.") { Problem = ImageProblem.Memory }; }
    }
}
