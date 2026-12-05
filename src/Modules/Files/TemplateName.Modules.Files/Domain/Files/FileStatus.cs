namespace TemplateName.Modules.Files.Domain.Files;

/// <summary>
/// Where a file is in its processing. A deletion is the soft-delete flag, not a status. The numeric values are persisted, so they never
/// change or get reused.
/// </summary>
internal enum FileStatus : byte
{
    Scanning = 1,
    Available = 2,
    Quarantined = 3,
}
