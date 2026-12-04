using System.Text;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Inspection;
using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.UnitTests.Files.Inspection;

public sealed class FileTypePolicyTests
{
    private const string Jpeg = "FFD8FFE000104A464946";
    private const string Png = "89504E470D0A1A0A0000000D49484452";
    private const string Gif = "474946383961010001000000";
    private const string Webp = "52494646A40000005745425056503820";
    private const string Pdf = "255044462D312E37";
    private const string Zip = "504B0304140006000800";
    private const string Mp4 = "000000186674797069736F6D00000200";
    private const string Webm = "1A45DFA3010000000000001F";

    private const string DocxType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    [Theory]
    [InlineData("holiday.jpg", Jpeg, "Image", "image/jpeg", "jpg")]
    [InlineData("holiday.png", Png, "Image", "image/png", "png")]
    [InlineData("holiday.webp", Webp, "Image", "image/webp", "webp")]
    [InlineData("holiday.gif", Gif, "Image", "image/gif", "gif")]
    [InlineData("report.pdf", Pdf, "Document", "application/pdf", "pdf")]
    [InlineData("letter.docx", Zip, "Document", DocxType, "docx")]
    [InlineData("budget.xlsx", Zip, "Document", XlsxType, "xlsx")]
    [InlineData("clip.mp4", Mp4, "Video", "video/mp4", "mp4")]
    [InlineData("clip.webm", Webm, "Video", "video/webm", "webm")]
    public void Evaluate_accepts_each_allowed_type_with_its_real_header(
        string fileName, string hex, string kind, string contentType, string extension)
    {
        var result = FileTypePolicy.Evaluate(ShippedAllowlist(), fileName, Convert.FromHexString(hex));

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(new AcceptedFile(Enum.Parse<FileKind>(kind), contentType, extension));
    }

    [Theory]
    [InlineData("data.csv", "id,name\r\n1,Ana\r\n", "text/csv", "csv")]
    [InlineData("notes.txt", "some notes \u4f60\u597d\n", "text/plain", "txt")]
    public void Evaluate_accepts_text_for_csv_and_txt(string fileName, string content, string contentType, string extension)
    {
        var result = FileTypePolicy.Evaluate(ShippedAllowlist(), fileName, Encoding.UTF8.GetBytes(content));

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(new AcceptedFile(FileKind.Document, contentType, extension));
    }

    [Theory]
    [InlineData("report.pdf", Png)]
    [InlineData("photo.png", Jpeg)]
    [InlineData("photo.jpg", Gif)]
    [InlineData("photo.webp", Png)]
    [InlineData("letter.docx", Pdf)]
    [InlineData("budget.xlsx", Png)]
    [InlineData("clip.mp4", Webm)]
    [InlineData("clip.webm", Mp4)]
    [InlineData("data.csv", Png)]
    [InlineData("notes.txt", Zip)]
    [InlineData("photo.png", Zip)]
    [InlineData("letter.docx", Jpeg)]
    public void Evaluate_refuses_a_file_whose_content_is_another_type(string fileName, string hex)
    {
        var result = FileTypePolicy.Evaluate(ShippedAllowlist(), fileName, Convert.FromHexString(hex));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(FileErrors.ContentMismatch);
    }

    [Theory]
    [InlineData("photo.jpg", "<html><script>alert(1)</script></html>")]
    [InlineData("report.pdf", "<!doctype html><p>hi</p>")]
    [InlineData("photo.png", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script/></svg>")]
    public void Evaluate_refuses_a_markup_payload_under_a_binary_extension(string fileName, string content)
    {
        var result = FileTypePolicy.Evaluate(ShippedAllowlist(), fileName, Encoding.UTF8.GetBytes(content));

        result.Error.ShouldBe(FileErrors.ContentMismatch);
    }

    [Theory]
    [InlineData("data.csv", "0102030405060708")]
    [InlineData("notes.txt", "48656C6C6F00576F726C64")]
    [InlineData("notes.txt", "FFFE48006500")]
    public void Evaluate_refuses_csv_and_txt_that_are_not_printable_text(string fileName, string hex)
    {
        FileTypePolicy.Evaluate(ShippedAllowlist(), fileName, Convert.FromHexString(hex)).Error.ShouldBe(FileErrors.ContentMismatch);
    }

    [Theory]
    [InlineData("vector.svg")]
    [InlineData("vector.svgz")]
    [InlineData("page.html")]
    [InlineData("page.htm")]
    [InlineData("page.xhtml")]
    [InlineData("VECTOR.SVG")]
    public void Evaluate_refuses_script_capable_extensions_whatever_the_bytes(string fileName)
    {
        byte[][] payloads =
        [
            "<svg xmlns=\"http://www.w3.org/2000/svg\"><script/></svg>"u8.ToArray(),
            "<html><script>alert(1)</script></html>"u8.ToArray(),
            Convert.FromHexString(Png),
            Convert.FromHexString(Jpeg),
            [],
        ];

        foreach (var payload in payloads)
        {
            FileTypePolicy.Evaluate(ShippedAllowlist(), fileName, payload).Error.ShouldBe(FileErrors.TypeNotAllowed);
        }
    }

    [Theory]
    [InlineData("vector.svg")]
    [InlineData("page.html")]
    public void Evaluate_refuses_script_capable_extensions_even_when_an_operator_listed_them(string fileName)
    {
        var options = ShippedAllowlist();
        options.Kinds[FileKind.Image].Extensions = [.. options.Kinds[FileKind.Image].Extensions, "svg", "html"];
        options.Kinds[FileKind.Document].Extensions = [.. options.Kinds[FileKind.Document].Extensions, "svg", "html"];

        FileTypePolicy.Evaluate(options, fileName, "<svg/>"u8).Error.ShouldBe(FileErrors.TypeNotAllowed);
    }

    [Theory]
    [InlineData("malware.exe")]
    [InlineData("report.pdf.exe")]
    [InlineData("archive.zip")]
    [InlineData("noextension")]
    [InlineData("trailingdot.")]
    [InlineData("trailingspace.pdf ")]
    [InlineData("")]
    [InlineData(".")]
    public void Evaluate_refuses_an_extension_that_is_not_allowlisted(string fileName)
    {
        FileTypePolicy.Evaluate(ShippedAllowlist(), fileName, Convert.FromHexString(Pdf)).Error.ShouldBe(FileErrors.TypeNotAllowed);
    }

    [Fact]
    public void Evaluate_refuses_an_extension_the_operator_removed_from_the_allowlist()
    {
        var options = ShippedAllowlist();
        options.Kinds[FileKind.Image].Extensions = ["jpg", "png"];

        FileTypePolicy.Evaluate(options, "photo.gif", Convert.FromHexString(Gif)).Error.ShouldBe(FileErrors.TypeNotAllowed);
        FileTypePolicy.Evaluate(options, "photo.png", Convert.FromHexString(Png)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Evaluate_refuses_an_extension_that_is_listed_but_cannot_be_checked_by_content()
    {
        var options = ShippedAllowlist();
        options.Kinds[FileKind.Document].Extensions = [.. options.Kinds[FileKind.Document].Extensions, "pptx"];

        FileTypePolicy.Evaluate(options, "deck.pptx", Convert.FromHexString(Zip)).Error.ShouldBe(FileErrors.TypeNotAllowed);
    }

    [Fact]
    public void Evaluate_takes_the_kind_from_the_type_not_from_where_the_operator_listed_it()
    {
        var options = ShippedAllowlist();
        options.Kinds[FileKind.Document].Extensions = ["docx", "xlsx", "csv", "txt"];
        options.Kinds[FileKind.Video].Extensions = ["mp4", "webm", "pdf"];

        FileTypePolicy.Evaluate(options, "report.pdf", Convert.FromHexString(Pdf)).Error.ShouldBe(FileErrors.TypeNotAllowed);
    }

    [Theory]
    [InlineData("PHOTO.JPG", Jpeg, "image/jpeg", "jpg")]
    [InlineData("Photo.Png", Png, "image/png", "png")]
    [InlineData("archive.tar.png", Png, "image/png", "png")]
    [InlineData("my.holiday.photo.png", Png, "image/png", "png")]
    [InlineData("C:\\Users\\ana\\scan.png", Png, "image/png", "png")]
    [InlineData("../dir.v2/scan.png", Png, "image/png", "png")]
    public void Evaluate_matches_the_last_extension_without_regard_to_case(string fileName, string hex, string contentType, string extension)
    {
        var result = FileTypePolicy.Evaluate(ShippedAllowlist(), fileName, Convert.FromHexString(hex));

        result.Value.ShouldBe(new AcceptedFile(FileKind.Image, contentType, extension));
    }

    [Fact]
    public void Evaluate_ignores_dots_in_the_folder_part_of_the_name()
    {
        FileTypePolicy.Evaluate(ShippedAllowlist(), "v1.2/readme", "hello"u8).Error.ShouldBe(FileErrors.TypeNotAllowed);
    }

    [Fact]
    public void Evaluate_accepts_a_png_followed_by_a_script()
    {
        byte[] head = [.. Convert.FromHexString(Png), .. "<script>alert(1)</script>"u8];

        FileTypePolicy.Evaluate(ShippedAllowlist(), "photo.png", head).Value.ContentType.ShouldBe("image/png");
    }

    [Theory]
    [InlineData("photo.png", "")]
    [InlineData("photo.png", "89504E")]
    [InlineData("photo.jpg", "FFD8")]
    [InlineData("report.pdf", "2550")]
    [InlineData("notes.txt", "")]
    [InlineData("clip.mp4", "00000018")]
    public void Evaluate_refuses_an_empty_or_truncated_head(string fileName, string hex)
    {
        var result = FileTypePolicy.Evaluate(ShippedAllowlist(), fileName, Convert.FromHexString(hex));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(FileErrors.ContentMismatch);
    }

    private static FilesOptions ShippedAllowlist() => new()
    {
        Kinds = new Dictionary<FileKind, FileKindOptions>
        {
            [FileKind.Image] = new() { Extensions = ["jpg", "png", "webp", "gif"], MaxBytes = 10 * 1024 * 1024 },
            [FileKind.Document] = new() { Extensions = ["pdf", "docx", "xlsx", "csv", "txt"], MaxBytes = 25 * 1024 * 1024 },
            [FileKind.Video] = new() { Extensions = ["mp4", "webm"], MaxBytes = 500 * 1024 * 1024 },
        },
    };
}
