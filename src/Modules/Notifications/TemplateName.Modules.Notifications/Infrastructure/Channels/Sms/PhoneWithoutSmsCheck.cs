using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TemplateName.Modules.Notifications.Application.Sms;

namespace TemplateName.Modules.Notifications.Infrastructure.Channels.Sms;

/// <summary>
/// A start-up warning for one misconfiguration: <c>Auth:Phone:Enabled</c> on while <see cref="SmsOptions.SectionName"/>:Enabled is off.
/// Auth then stores phone verification codes and publishes the event, but with the SMS channel off the event is recorded with nothing to
/// deliver, so no text is ever sent, and every request still spends the user's resend cooldown and daily cap. Auth cannot check this (it
/// does not know the Notifications module, and a project generated without it has nothing to say it), so the check lives here and reads
/// the other module's key, as <c>LegacyEmailSettingsCheck</c> does. It only warns: a project may turn the channel on later.
/// </summary>
internal sealed partial class PhoneWithoutSmsCheck(IConfiguration configuration, ILogger<PhoneWithoutSmsCheck> logger) : IHostedService
{
    internal const string PhoneEnabledKey = "Auth:Phone:Enabled";

    internal const string SmsEnabledKey = $"{SmsOptions.SectionName}:{nameof(SmsOptions.Enabled)}";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (configuration.GetValue<bool>(PhoneEnabledKey) && !configuration.GetValue<bool>(SmsEnabledKey))
        {
            LogPhoneWithoutSms(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Auth:Phone:Enabled is true but Notifications:Sms:Enabled is false: phone verification codes are stored but never texted, and each request still spends the user's cooldown and daily cap. Turn both on together (docs/modules/notifications.md#sms-channel).")]
    private static partial void LogPhoneWithoutSms(ILogger logger);
}
