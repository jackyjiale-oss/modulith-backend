using FluentValidation.TestHelper;
using TemplateName.Modules.Files.Application.Files.Upload;

namespace TemplateName.UnitTests.Files.Upload;

public sealed class UploadFileCommandValidatorTests
{
    private readonly UploadFileCommandValidator _sut = new();

    [Fact]
    public void Valid_command_passes()
    {
        _sut.TestValidate(ValidCommand()).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void A_command_without_a_declared_type_passes()
    {
        _sut.TestValidate(ValidCommand() with { DeclaredContentType = null }).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_file_name_fails(string fileName)
    {
        _sut.TestValidate(ValidCommand() with { FileName = fileName }).ShouldHaveValidationErrorFor(command => command.FileName);
    }

    [Fact]
    public void Missing_content_fails()
    {
        _sut.TestValidate(ValidCommand() with { Content = null! }).ShouldHaveValidationErrorFor(command => command.Content);
    }

    private static UploadFileCommand ValidCommand() => new(new MemoryStream([1]), "holiday.png", "image/png");
}
