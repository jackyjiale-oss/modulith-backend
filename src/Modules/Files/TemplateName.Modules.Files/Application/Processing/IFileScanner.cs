namespace TemplateName.Modules.Files.Application.Processing;

/// <summary>What a scanner decided about a file's bytes.</summary>
internal enum ScanVerdict
{
    Clean,
    Infected,
}

/// <summary>
/// Checks a stored file for malware before it becomes available. The module ships <see cref="PassThroughFileScanner"/>; a project plugs a
/// real scanner (ClamAV, a cloud scanning service) in by replacing the registration. A scanner that cannot reach its engine throws, so the
/// outbox retries the file rather than letting it through.
/// </summary>
internal interface IFileScanner
{
    /// <summary>Scans <paramref name="content"/> (forward only; the caller disposes it).</summary>
    Task<ScanVerdict> ScanAsync(Stream content, CancellationToken cancellationToken);
}
