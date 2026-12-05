namespace TemplateName.Modules.Files.Application.Files.Upload;

/// <summary>Thrown by <see cref="LimitedHashingStream"/> on the read that takes the bytes received past the cap.</summary>
internal sealed class UploadTooLargeException(long maxBytes)
    : Exception($"The upload is larger than {maxBytes} bytes.")
{
    /// <summary>The cap that was crossed, in bytes.</summary>
    public long MaxBytes { get; } = maxBytes;
}
