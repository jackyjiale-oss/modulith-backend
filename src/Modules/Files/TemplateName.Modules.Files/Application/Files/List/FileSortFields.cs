using TemplateName.Application.Common.Pagination;

namespace TemplateName.Modules.Files.Application.Files.List;

/// <summary>
/// The sort allow-list of both file lists, the owner's and the administrators'. Each field has an index ending in <c>(Column, Id)</c> for
/// the administrators' list and one ending in <c>(OwnerUserId, Column, Id)</c> for the owner's (<c>FileObjectConfiguration</c>, review
/// P7); the administrators' <c>ownerUserId</c> filter uses the owner's indexes, and <c>status</c> narrows the rows an index returns.
/// </summary>
internal static class FileSortFields
{
    public const string Default = "-createdAt";

    public static readonly SortField CreatedAt = new("createdAt", "[CreatedAt]", typeof(DateTime));

    public static readonly SortField SizeBytes = new("sizeBytes", "[SizeBytes]", typeof(long));

    public static readonly SortField FileName = new("fileName", "[OriginalFileName]", typeof(string));

    public static readonly SortField Id = new("id", "[Id]", typeof(Guid));

    public static readonly IReadOnlyList<SortField> Allowed = [CreatedAt, SizeBytes, FileName];

    /// <summary>The value of <paramref name="field"/> in <paramref name="row"/>, as read from the database.</summary>
    public static object ValueOf(FileRow row, SortField field)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (field == CreatedAt)
        {
            return row.CreatedAt;
        }

        if (field == SizeBytes)
        {
            return row.SizeBytes;
        }

        if (field == FileName)
        {
            return row.OriginalFileName;
        }

        return field == Id ? row.Id : throw new ArgumentOutOfRangeException(nameof(field), field.Name, "Not a file sort field.");
    }
}
