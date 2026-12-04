using FluentValidation;

namespace TemplateName.Modules.Files.Application.Files.Upload;

internal sealed class UploadFileCommandValidator : AbstractValidator<UploadFileCommand>
{
    public UploadFileCommandValidator()
    {
        RuleFor(command => command.Content).NotNull();
        RuleFor(command => command.FileName).NotEmpty();
    }
}
