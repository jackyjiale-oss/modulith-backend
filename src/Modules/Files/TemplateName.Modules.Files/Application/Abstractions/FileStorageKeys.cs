using System.Text.RegularExpressions;

namespace TemplateName.Modules.Files.Application.Abstractions;

/// <summary>
/// The keys <see cref="IFileStorage"/> accepts: <c>tmp/{guid}</c> for an upload in flight and <c>{yyyy}/{MM}/{guid}</c> for an accepted
/// one, the guid in lower case with dashes (<see cref="Guid.ToString()"/>). Keys are always generated here, never built from a
/// client-supplied name, so a hostile file name (<c>CON</c>, <c>..\evil</c>) cannot reach a path.
/// </summary>
internal static partial class FileStorageKeys
{
    /// <summary>The folder of uploads that are not yet accepted.</summary>
    internal const string TemporaryPrefix = "tmp";

    /// <summary>A new key for an upload in flight.</summary>
    internal static string NewTemporary() => $"{TemporaryPrefix}/{Guid.NewGuid()}";

    /// <summary>A new key for an accepted upload, filed under the year and month of <paramref name="now"/> in universal time.</summary>
    internal static string NewFinal(DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        return $"{utc.Year:D4}/{utc.Month:D2}/{Guid.NewGuid()}";
    }

    /// <summary>Whether <paramref name="key"/> is exactly one of the two key shapes.</summary>
    internal static bool IsKey(string? key) => key is not null && Key().IsMatch(key);

    /// <summary>Whether <paramref name="prefix"/> names a folder of keys: <c>tmp</c>, a year or a month (<c>2026/05</c>).</summary>
    internal static bool IsPrefix(string? prefix) => prefix is not null && Prefix().IsMatch(prefix);

    // \z, not $, because $ also matches before a trailing newline; [0-9], not \d, because \d matches digits of other scripts.
    [GeneratedRegex(
        "^(?:tmp|[0-9]{4}/(?:0[1-9]|1[0-2]))/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Key();

    [GeneratedRegex("^(?:tmp|[0-9]{4}(?:/(?:0[1-9]|1[0-2]))?)\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Prefix();
}
