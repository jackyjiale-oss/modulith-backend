using System.Net.Http.Headers;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Endpoints;

namespace TemplateName.UnitTests.Files.Endpoints;

public sealed class FileDownloadsTests
{
    [Theory]
    [InlineData(nameof(FileKind.Image), "image/png", true)]
    [InlineData(nameof(FileKind.Image), "image/gif", true)]
    [InlineData(nameof(FileKind.Video), "video/mp4", true)]
    [InlineData(nameof(FileKind.Document), "application/pdf", true)]
    [InlineData(nameof(FileKind.Document), "text/plain", false)]
    [InlineData(nameof(FileKind.Document), "text/csv", false)]
    [InlineData(nameof(FileKind.Document), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", false)]
    [InlineData(nameof(FileKind.Document), "application/pdf; charset=utf-8", false)]
    [InlineData(nameof(FileKind.Document), "APPLICATION/PDF", false)]
    public void Only_images_videos_and_pdf_documents_may_be_shown_inline(string kind, string contentType, bool expected)
        => FileDownloads.MayBeShownInline(Enum.Parse<FileKind>(kind), contentType).ShouldBe(expected);

    [Fact]
    public void An_ascii_name_is_an_attachment_with_both_parameters()
    {
        var header = ContentDispositionHeaderValue.Parse(FileDownloads.ContentDisposition("report 2026.pdf", inline: false));

        header.DispositionType.ShouldBe("attachment");
        header.FileName!.Trim('"').ShouldBe("report 2026.pdf");
        header.FileNameStar.ShouldBe("report 2026.pdf");
    }

    [Fact]
    public void Inline_is_written_when_asked()
        => FileDownloads.ContentDisposition("photo.png", inline: true).ShouldStartWith("inline;");

    [Theory]
    [InlineData("résumé 日本.pdf")]
    [InlineData("evil\"; filename=other.exe.pdf")]
    [InlineData("line\r\nX-Injected: yes.pdf")]
    [InlineData("back\\slash%41'quote*.pdf")]
    [InlineData("\u202Egpj.exe")]
    public void A_hostile_or_non_ascii_name_is_encoded_and_round_trips_through_filename_star(string fileName)
    {
        var value = FileDownloads.ContentDisposition(fileName, inline: false);

        // Printable ASCII only: nothing can end the header or start another.
        value.ShouldAllBe(character => character >= 0x20 && character < 0x7F);
        var header = ContentDispositionHeaderValue.Parse(value);
        header.DispositionType.ShouldBe("attachment");
        header.FileNameStar.ShouldBe(fileName);
        header.Parameters.Count(parameter => parameter.Name.Equals("filename", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
        header.Parameters.Count(parameter => parameter.Name.Equals("filename*", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
    }
}
