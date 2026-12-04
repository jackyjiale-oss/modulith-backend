namespace TemplateName.Modules.Files.Application.Processing;

/// <summary>
/// The default <see cref="IFileScanner"/>: reports every file <see cref="ScanVerdict.Clean"/> without reading it. It is a seam, not a
/// scanner; a project replaces the registration (<c>services.Replace(ServiceDescriptor.Scoped&lt;IFileScanner, MyScanner&gt;())</c>
/// after <c>AddFilesModule</c>) to plug a real one in.
/// </summary>
internal sealed class PassThroughFileScanner : IFileScanner
{
    public Task<ScanVerdict> ScanAsync(Stream content, CancellationToken cancellationToken) => Task.FromResult(ScanVerdict.Clean);
}
