namespace TemplateName.Modules.Files.Application.Processing;

/// <summary>The default <see cref="IVideoPosterGenerator"/>: makes no poster, so a video is stored without a thumbnail.</summary>
internal sealed class NoVideoPosterGenerator : IVideoPosterGenerator
{
    public Task<Stream?> CreatePosterAsync(string storageKey, string detectedContentType, CancellationToken cancellationToken)
        => Task.FromResult<Stream?>(null);
}
