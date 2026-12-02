using System.Globalization;
using FluentValidation;
using TemplateName.Modules.Notifications.Domain.PushDevices;

namespace TemplateName.Modules.Notifications.Application.Devices.Register;

internal sealed class RegisterDeviceCommandValidator : AbstractValidator<RegisterDeviceCommand>
{
    public RegisterDeviceCommandValidator()
    {
        // An FCM token has no white space, control character or invisible format character (a zero-width space, a byte-order mark, a
        // bidi override, a soft hyphen: Unicode category Cf); one that does is not a token, and two that differ by an invisible one
        // would be two devices for one token. The message never quotes the token.
        RuleFor(command => command.Token)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .MaximumLength(PushDevice.MaxTokenLength)
            .Must(token => !token.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || char.GetUnicodeCategory(character) == UnicodeCategory.Format))
            .WithMessage("'{PropertyName}' must not contain white space, control or invisible format characters.");
        RuleFor(command => command.Platform).IsInEnum();
        RuleFor(command => command.DeviceName).MaximumLength(PushDevice.MaxDeviceNameLength);
        RuleFor(command => command.AppVersion).MaximumLength(PushDevice.MaxAppVersionLength);
    }
}
