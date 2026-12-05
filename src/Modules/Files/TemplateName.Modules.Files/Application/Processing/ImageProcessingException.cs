namespace TemplateName.Modules.Files.Application.Processing;

/// <summary>
/// The upload is not an image the processor can decode (corrupt, truncated, or not the type it was sniffed as). The file is
/// quarantined, not retried: the same bytes would fail again.
/// </summary>
internal sealed class ImageProcessingException : Exception
{
    public ImageProcessingException()
    {
    }

    public ImageProcessingException(string message)
        : base(message)
    {
    }

    public ImageProcessingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
