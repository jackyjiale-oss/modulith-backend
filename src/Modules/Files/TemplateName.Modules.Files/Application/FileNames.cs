using System.Globalization;
using System.Text;

namespace TemplateName.Modules.Files.Application;

/// <summary>
/// Turns the name a client sent into the display name stored in <c>OriginalFileName</c>. The result is for display and the download's
/// <c>Content-Disposition</c> only and never forms a path: storage keys are generated GUIDs (<c>FileStorageKeys</c>). That is also why a
/// Windows device name such as <c>CON</c> or <c>nul.txt</c> is left as it is: it is a harmless string here.
/// </summary>
internal static class FileNames
{
    /// <summary>The longest display name, in UTF-16 code units; the width of the <c>OriginalFileName</c> column.</summary>
    internal const int MaxLength = 255;

    /// <summary>The name used when nothing is left of the client's.</summary>
    internal const string Fallback = "file";

    private const string Reserved = "<>:\"/\\|?*";

    /// <summary>
    /// Keeps the last path segment (after <c>/</c> or <c>\</c>); removes control characters, every Unicode format character (the
    /// bidirectional controls, which can disguise an extension as in <c>invoice&#x202E;gpj.exe</c>, and invisible ones such as zero-width spaces,
    /// word joiners and the byte order mark), unpaired surrogates and the characters Windows reserves in names (<c>&lt;&gt;:"/\|?*</c>); trims
    /// surrounding white space and trailing dots and spaces; caps the result at <see cref="MaxLength"/> without splitting a character, by
    /// cutting the stem so that the last extension stays (a long name cannot push its real extension out of view); and falls back to
    /// <see cref="Fallback"/> when nothing is left.
    /// </summary>
    public static string Sanitise(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);

        var name = fileName.AsSpan();
        name = name[(name.LastIndexOfAny('/', '\\') + 1)..];

        var kept = new StringBuilder(Math.Min(name.Length, MaxLength * 2));
        for (var index = 0; index < name.Length; index++)
        {
            var character = name[index];
            if (char.IsHighSurrogate(character) && index + 1 < name.Length && char.IsLowSurrogate(name[index + 1]))
            {
                // A format character outside the Basic Multilingual Plane (such as the tag characters) is removed as well.
                if (CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(character, name[index + 1])) != UnicodeCategory.Format)
                {
                    kept.Append(character).Append(name[index + 1]);
                }

                index++;
                continue;
            }

            if (!IsRemoved(character))
            {
                kept.Append(character);
            }
        }

        var trimmed = Trim(kept.ToString());
        var capped = Trim(Cap(trimmed));

        return capped.Length == 0 ? Fallback : capped;
    }

    private static bool IsRemoved(char character) =>
        char.IsControl(character)
        || char.IsSurrogate(character)
        || CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.Format
        || Reserved.Contains(character, StringComparison.Ordinal);

    private static string Trim(string name) => name.Trim().TrimEnd('.', ' ');

    /// <summary>
    /// <paramref name="name"/> cut to <see cref="MaxLength"/>: the stem is cut and the last extension (from the last dot, when that dot is
    /// not the first character) kept, unless the extension alone leaves no room for a stem; then the name is cut at the end.
    /// </summary>
    private static string Cap(string name)
    {
        if (name.Length <= MaxLength)
        {
            return name;
        }

        var dot = name.LastIndexOf('.');
        if (dot > 0 && name.Length - dot < MaxLength)
        {
            var extension = name[dot..];
            return Prefix(name[..dot], MaxLength - extension.Length) + extension;
        }

        return Prefix(name, MaxLength);
    }

    /// <summary>The longest prefix of whole text elements (so never half of a surrogate pair) that fits in <paramref name="maxLength"/>.</summary>
    private static string Prefix(string name, int maxLength)
    {
        var length = 0;
        var elements = StringInfo.GetTextElementEnumerator(name);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (length + element.Length > maxLength)
            {
                break;
            }

            length += element.Length;
        }

        return name[..length];
    }
}
