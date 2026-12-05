using System.Text;
using TemplateName.Modules.Files.Application.Inspection;

namespace TemplateName.UnitTests.Files.Inspection;

public sealed class FileTypeSnifferTests
{
    [Theory]
    [InlineData("FFD8FFE000104A464946", "image/jpeg", "jpeg")]
    [InlineData("89504E470D0A1A0A0000000D49484452", "image/png", "png")]
    [InlineData("474946383761010001000000", "image/gif", "gif")]
    [InlineData("474946383961010001000000", "image/gif", "gif")]
    [InlineData("52494646A40000005745425056503820", "image/webp", "webp")]
    [InlineData("255044462D312E37", "application/pdf", "pdf")]
    [InlineData("504B0304140006000800", "application/zip", "zip")]
    [InlineData("000000186674797069736F6D0000020069736F6D", "video/mp4", "mp4")]
    [InlineData("1A45DFA3010000000000001F", "video/webm", "webm")]
    public void Detect_recognises_each_signature(string hex, string contentType, string family)
    {
        var result = FileTypeSniffer.Detect(Convert.FromHexString(hex));

        result.ShouldBe(new SniffResult(true, contentType, family));
    }

    [Theory]
    [InlineData("A,B\r\n1,2\r\n")]
    [InlineData("plain words\nover two lines\ttabbed\n")]
    [InlineData("<!doctype html><html><body>hi</body></html>")]
    [InlineData("naïve café 你好 \U0001F600")]
    public void Detect_treats_printable_utf8_as_text(string text)
    {
        FileTypeSniffer.Detect(Encoding.UTF8.GetBytes(text)).ShouldBe(new SniffResult(true, "text/plain", "text"));
    }

    [Fact]
    public void Detect_treats_a_utf8_byte_order_mark_as_text()
    {
        byte[] head = [0xEF, 0xBB, 0xBF, .. "a,b\n"u8];

        FileTypeSniffer.Detect(head).Family.ShouldBe("text");
    }

    [Fact]
    public void Detect_allows_text_cut_inside_a_multibyte_character()
    {
        // The head is a fixed-size prefix of the stream, so it may end halfway through a character.
        var bytes = Encoding.UTF8.GetBytes("abc你");

        FileTypeSniffer.Detect(bytes.AsSpan(0, bytes.Length - 1)).Family.ShouldBe("text");
    }

    [Theory]
    [InlineData("48656C6C6F00576F726C64")]
    [InlineData("FFFE48006500")]
    [InlineData("0102030405060708")]
    [InlineData("4142431B5B30")]
    [InlineData("414243FF")]
    public void Detect_refuses_text_with_nul_control_or_invalid_utf8(string hex)
    {
        FileTypeSniffer.Detect(Convert.FromHexString(hex)).ShouldBe(new SniffResult(false, string.Empty, string.Empty));
    }

    [Fact]
    public void Detect_accepts_a_png_with_a_script_after_the_image_data()
    {
        // The sniff reads the header only; the image re-encode (a later step) drops whatever follows the pixels.
        byte[] head = [.. Convert.FromHexString("89504E470D0A1A0A0000000D49484452"), .. "<script>alert(1)</script>"u8];

        FileTypeSniffer.Detect(head).ShouldBe(new SniffResult(true, "image/png", "png"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("89504E")]
    [InlineData("FFD8")]
    [InlineData("504B03")]
    [InlineData("1A45DF")]
    [InlineData("52494646A4000000")]
    [InlineData("000000186674")]
    public void Detect_refuses_an_empty_or_truncated_head(string hex)
    {
        FileTypeSniffer.Detect(Convert.FromHexString(hex)).Recognised.ShouldBeFalse();
    }

    [Theory]
    [InlineData("474946383261010001000000")] // GIF82a
    [InlineData("5249464600000000415649204C495354")] // RIFF AVI, not WEBP
    [InlineData("00000018667479")] // ftyp one byte short
    [InlineData("000000000066747970")] // ftyp at offset 5, not 4
    [InlineData("504B0506000000000000")] // the end record of an empty zip
    public void Detect_refuses_near_misses_of_a_signature(string hex)
    {
        FileTypeSniffer.Detect(Convert.FromHexString(hex)).Recognised.ShouldBeFalse();
    }
}
