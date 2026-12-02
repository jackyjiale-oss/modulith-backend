using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Auth;
using TemplateName.Modules.Auth.Application.Phone;
using TemplateName.Modules.Auth.Infrastructure.Retention;
using TemplateName.UnitTests.Application;

namespace TemplateName.UnitTests.Auth.Phone;

/// <summary>
/// ADR 0040 accepts the weak hash of a 6-digit phone code "only while its controls hold", one of which is the daily cleanup that deletes
/// codes a day after they expire. That cleanup is configuration (<c>Auth:Retention:PhoneVerificationCodes</c>, null or zero turns it off), so
/// with the phone routes on the start-up check warns when it is off or loosened past a week. It never stops the host.
/// </summary>
public sealed class PhoneRetentionCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<RecordingLogger<PhoneRetentionCheck>> RunAsync(bool phoneEnabled, double? retentionDays)
    {
        var logger = new RecordingLogger<PhoneRetentionCheck>();
        var retention = new AuthRetentionOptions { PhoneVerificationCodes = retentionDays is { } days ? TimeSpan.FromDays(days) : null };

        await new PhoneRetentionCheck(Options.Create(new PhoneOptions { Enabled = phoneEnabled }), Options.Create(retention), logger).StartAsync(Ct);

        return logger;
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(7.5)]
    [InlineData(365.0)]
    public async Task Phone_on_with_the_cleanup_off_or_loosened_warns_once_and_names_the_setting(double? retentionDays)
    {
        var logger = await RunAsync(phoneEnabled: true, retentionDays);

        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Message.ShouldContain("Auth:Retention:PhoneVerificationCodes");
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.5)]
    [InlineData(7.0)]
    public async Task Phone_on_with_a_cleanup_of_a_week_or_less_stays_silent(double retentionDays)
    {
        var logger = await RunAsync(phoneEnabled: true, retentionDays);

        logger.Entries.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(365.0)]
    public async Task Phone_off_stays_silent_whatever_the_cleanup(double? retentionDays)
    {
        var logger = await RunAsync(phoneEnabled: false, retentionDays);

        logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public void AuthModule_registers_the_check_to_run_when_the_host_starts()
    {
        var services = new ServiceCollection();

        AuthModule.AddRetention(services, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        services.Any(descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == typeof(PhoneRetentionCheck))
            .ShouldBeTrue();
    }
}
