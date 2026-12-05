namespace TemplateName.Modules.Files.Domain.Files;

/// <summary>The broad family of a stored file. The numeric values are persisted, so they never change or get reused.</summary>
internal enum FileKind : byte
{
    Image = 1,
    Document = 2,
    Video = 3,
}
