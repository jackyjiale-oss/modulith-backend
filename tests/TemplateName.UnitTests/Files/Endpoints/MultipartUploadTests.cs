using System.Text;
using Microsoft.AspNetCore.Http;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Endpoints;

namespace TemplateName.UnitTests.Files.Endpoints;

public sealed class MultipartUploadTests
{
    private const string Boundary = "unit-boundary";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reads_the_file_part_as_a_stream_with_its_name_and_type()
    {
        var request = Request(FilePart("filename=\"photo.jpg\"", "image/jpeg", "JPEGBYTES"));

        var result = await MultipartUpload.ReadSingleFileAsync(request, Ct);

        result.IsSuccess.ShouldBeTrue();
        result.Value.FileName.ShouldBe("photo.jpg");
        result.Value.ContentType.ShouldBe("image/jpeg");
        (await new StreamReader(result.Value.Content).ReadToEndAsync(Ct)).ShouldBe("JPEGBYTES");
    }

    [Fact]
    public async Task Prefers_the_encoded_file_name()
    {
        var request = Request(FilePart("filename=\"fallback.jpg\"; filename*=UTF-8''%E7%85%A7%E7%89%87.jpg", "image/jpeg", "x"));

        var result = await MultipartUpload.ReadSingleFileAsync(request, Ct);

        result.Value.FileName.ShouldBe("照片.jpg");
    }

    [Fact]
    public async Task Skips_a_text_field_of_up_to_8_KiB_before_the_file()
    {
        var request = Request(Field(new string('a', MultipartUpload.MaxFieldBytes)), FilePart("filename=\"a.jpg\"", "image/jpeg", "x"));

        var result = await MultipartUpload.ReadSingleFileAsync(request, Ct);

        result.IsSuccess.ShouldBeTrue();
        result.Value.FileName.ShouldBe("a.jpg");
    }

    [Fact]
    public async Task A_text_field_over_8_KiB_is_malformed()
    {
        var request = Request(Field(new string('a', MultipartUpload.MaxFieldBytes + 1)), FilePart("filename=\"a.jpg\"", "image/jpeg", "x"));

        await ShouldBeMalformedAsync(request);
    }

    [Fact]
    public async Task An_upload_without_a_file_part_is_malformed()
        => await ShouldBeMalformedAsync(Request(Field("hello")));

    [Fact]
    public async Task An_empty_multipart_body_is_malformed()
        => await ShouldBeMalformedAsync(Request());

    [Fact]
    public async Task A_part_without_a_content_disposition_is_malformed()
        => await ShouldBeMalformedAsync(Request("Content-Type: text/plain\r\n\r\nx"));

    [Fact]
    public async Task A_file_part_with_an_empty_file_name_is_malformed()
        => await ShouldBeMalformedAsync(Request(FilePart("filename=\"   \"", "image/jpeg", "x")));

    [Fact]
    public async Task A_truncated_body_is_malformed()
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = $"multipart/form-data; boundary={Boundary}";
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes($"--{Boundary}\r\nContent-Disposition: form-data; name=\"a\""));

        await ShouldBeMalformedAsync(request);
    }

    [Fact]
    public async Task A_file_part_cut_off_before_its_boundary_reads_as_invalid_data()
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = $"multipart/form-data; boundary={Boundary}";
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            $"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.jpg\"\r\n\r\nno closing boundary"));

        var result = await MultipartUpload.ReadSingleFileAsync(request, Ct);

        result.IsSuccess.ShouldBeTrue();
        await Should.ThrowAsync<InvalidDataException>(() => result.Value.Content.CopyToAsync(Stream.Null, Ct));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("application/json")]
    [InlineData("multipart/mixed; boundary=b")]
    [InlineData("multipart/form-data")]
    [InlineData("multipart/form-data; boundary=\"\"")]
    public async Task A_request_that_is_not_form_data_with_a_boundary_is_malformed(string? contentType)
    {
        var request = Request(FilePart("filename=\"a.jpg\"", "image/jpeg", "x"));
        request.ContentType = contentType;

        await ShouldBeMalformedAsync(request);
    }

    [Fact]
    public async Task A_boundary_over_128_characters_is_malformed()
    {
        var boundary = new string('b', MultipartUpload.MaxBoundaryLength + 1);
        var request = new DefaultHttpContext().Request;
        request.ContentType = $"multipart/form-data; boundary={boundary}";
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.jpg\"\r\n\r\nx\r\n--{boundary}--\r\n"));

        await ShouldBeMalformedAsync(request);
    }

    [Fact]
    public async Task A_boundary_of_128_characters_is_accepted()
    {
        var boundary = new string('b', MultipartUpload.MaxBoundaryLength);
        var request = new DefaultHttpContext().Request;
        request.ContentType = $"multipart/form-data; boundary={boundary}";
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.jpg\"\r\n\r\nx\r\n--{boundary}--\r\n"));

        (await MultipartUpload.ReadSingleFileAsync(request, Ct)).IsSuccess.ShouldBeTrue();
    }

    private static async Task ShouldBeMalformedAsync(HttpRequest request)
    {
        var result = await MultipartUpload.ReadSingleFileAsync(request, Ct);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(FileErrors.MalformedUpload);
    }

    private static string Field(string value) => $"Content-Disposition: form-data; name=\"note\"\r\n\r\n{value}";

    private static string FilePart(string fileNameParameters, string contentType, string content)
        => $"Content-Disposition: form-data; name=\"file\"; {fileNameParameters}\r\nContent-Type: {contentType}\r\n\r\n{content}";

    private static HttpRequest Request(params string[] parts)
    {
        var body = new StringBuilder();
        foreach (var part in parts)
        {
            body.Append(CultureInvariant($"--{Boundary}\r\n{part}\r\n"));
        }

        body.Append(CultureInvariant($"--{Boundary}--\r\n"));
        var request = new DefaultHttpContext().Request;
        request.ContentType = $"multipart/form-data; boundary={Boundary}";
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body.ToString()));
        return request;
    }

    private static string CultureInvariant(FormattableString value) => FormattableString.Invariant(value);
}
