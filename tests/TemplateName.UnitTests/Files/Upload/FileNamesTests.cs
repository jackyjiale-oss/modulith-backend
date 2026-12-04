using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;

namespace TemplateName.UnitTests.Files.Upload;

public sealed class FileNamesTests
{
    [Theory]
    [InlineData("holiday.png", "holiday.png")]
    [InlineData("my report (final).pdf", "my report (final).pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..\\..\\windows\\system32\\evil.png", "evil.png")]
    [InlineData("C:\\Users\\someone\\Desktop\\photo.jpg", "photo.jpg")]
    [InlineData("folder/sub\\mixed.txt", "mixed.txt")]
    [InlineData("report.pdf...", "report.pdf")]
    [InlineData("report.pdf . . ", "report.pdf")]
    [InlineData("a<b>c:d\"e|f?g*h.png", "abcdefgh.png")]
    [InlineData("a\u0000b\r\n\t\u007f\u0085.png", "ab.png")]
    [InlineData("invoice\u202Egpj.exe", "invoicegpj.exe")]
    [InlineData("\u202Aa\u202Bb\u202Cc\u202Dd\u2066e\u2067f\u2068g\u2069h\u200Ei\u200F.png", "abcdefghi.png")]
    public void Sanitise_returns_a_safe_display_name(string fileName, string expected)
    {
        FileNames.Sanitise(fileName).ShouldBe(expected);
    }

    [Fact]
    public void Sanitise_removes_unpaired_surrogates()
    {
        // Built in code: an attribute argument cannot carry an unpaired surrogate intact.
        var name = "a" + (char)0xD800 + "b" + (char)0xDC00 + ".png";

        FileNames.Sanitise(name).ShouldBe("ab.png");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../")]
    [InlineData("..\\..\\")]
    [InlineData("\u202E\u0000")]
    [InlineData("<>:\"|?*")]
    public void Sanitise_falls_back_to_file_when_nothing_is_left(string fileName)
    {
        FileNames.Sanitise(fileName).ShouldBe("file");
    }

    [Fact]
    public void Sanitise_caps_a_1000_character_name_at_255_characters()
    {
        var name = new string('a', 996) + ".png";

        var sanitised = FileNames.Sanitise(name);

        sanitised.Length.ShouldBe(FileNames.MaxLength);
        sanitised.ShouldBe(new string('a', 255));
    }

    [Fact]
    public void Sanitise_never_splits_a_surrogate_pair_at_the_cap()
    {
        var name = new string('a', 254) + "\U0001F600" + "b.png";

        var sanitised = FileNames.Sanitise(name);

        sanitised.ShouldBe(new string('a', 254));
        char.IsSurrogate(sanitised[^1]).ShouldBeFalse();
    }

    [Fact]
    public void Sanitise_keeps_a_pair_that_fits_exactly()
    {
        var name = new string('a', 253) + "\U0001F600" + "tail";

        FileNames.Sanitise(name).ShouldBe(new string('a', 253) + "\U0001F600");
    }

    [Theory]
    [InlineData("CON", "CON")]
    [InlineData("nul.txt", "nul.txt")]
    [InlineData("com1.png", "com1.png")]
    [InlineData("..\\LPT1", "LPT1")]
    public void A_reserved_device_name_stays_a_display_string_and_never_reaches_a_key(string fileName, string expected)
    {
        var sanitised = FileNames.Sanitise(fileName);

        sanitised.ShouldBe(expected);

        // Storage keys are generated GUIDs, never built from the name, so even a device name cannot become a path.
        FileStorageKeys.IsKey(sanitised).ShouldBeFalse();
        FileStorageKeys.IsKey("tmp/" + sanitised).ShouldBeFalse();
        var key = FileStorageKeys.NewTemporary();
        FileStorageKeys.IsKey(key).ShouldBeTrue();
        key.ShouldNotContain(sanitised, Case.Insensitive);
    }
}
