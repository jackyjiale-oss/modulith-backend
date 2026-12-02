using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Auth.Application.Phone;

namespace TemplateName.Modules.Auth.Infrastructure.Retention;

/// <summary>
/// A start-up warning for a control the phone code design relies on. ADR 0040 accepts the weak hash of a 6-digit phone code only while
/// its controls hold, and one of them is <c>AuthPhoneVerificationCodesCleanup</c> deleting codes a day after they expire
/// (<see cref="AuthRetentionOptions.PhoneVerificationCodes"/>, one day by default). The retention is plain configuration, and null or zero
/// turns the cleanup off, so with <c>Auth:Phone:Enabled</c> on the check warns when it is off or longer than <see cref="LongestExpected"/>.
/// It only warns: the option's generic rule (zero turns a cleanup off) stays as it is for every other row.
/// </summary>
internal sealed partial class PhoneRetentionCheck(
    IOptions<PhoneOptions> phone,
    IOptions<AuthRetentionOptions> retention,
    ILogger<PhoneRetentionCheck> logger) : IHostedService
{
    /// <summary>The longest retention that is still read as "a day after expiry, give or take"; anything above it is a loosened control.</summary>
    internal static readonly TimeSpan LongestExpected = TimeSpan.FromDays(7);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!phone.Value.Enabled)
        {
            return Task.CompletedTask;
        }

        if (retention.Value.PhoneVerificationCodes is not { } kept || kept <= TimeSpan.Zero || kept > LongestExpected)
        {
            LogRetentionLoosened(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Auth:Phone:Enabled is true but Auth:Retention:PhoneVerificationCodes is off or longer than 7 days: phone verification codes are kept long after they expire, which ADR 0040's acceptance of their weak hash does not allow. Keep the default of one day.")]
    private static partial void LogRetentionLoosened(ILogger logger);
}
