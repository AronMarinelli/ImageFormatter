namespace ImageFormatter.Imaging;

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
}
