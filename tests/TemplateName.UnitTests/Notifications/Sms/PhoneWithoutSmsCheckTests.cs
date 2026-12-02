using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TemplateName.Modules.Notifications;
using TemplateName.Modules.Notifications.Infrastructure.Channels.Sms;
using TemplateName.UnitTests.Application;

namespace TemplateName.UnitTests.Notifications.Sms;

/// <summary>
/// A host with <c>Auth:Phone:Enabled</c> on and <c>Notifications:Sms:Enabled</c> off stores phone verification codes that nothing texts
/// (the event is recorded with nothing to deliver) while each request still spends the user's cooldown and daily cap. The start-up check
/// warns once; it never stops the host.
/// </summary>
public sealed class PhoneWithoutSmsCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<RecordingLogger<PhoneWithoutSmsCheck>> RunAsync(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(setting => setting.Key, setting => (string?)setting.Value))
            .Build();
        var logger = new RecordingLogger<PhoneWithoutSmsCheck>();

        await new PhoneWithoutSmsCheck(configuration, logger).StartAsync(Ct);

        return logger;
    }

    [Fact]
    public async Task Phone_on_and_sms_off_warns_once_and_names_both_settings()
    {
        var logger = await RunAsync(("Auth:Phone:Enabled", "true"), ("Notifications:Sms:Enabled", "false"));

        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Message.ShouldContain("Auth:Phone:Enabled");
        entry.Message.ShouldContain("Notifications:Sms:Enabled");
    }

    [Fact]
    public async Task Phone_on_and_sms_not_configured_warns_because_a_missing_key_is_off()
    {
        var logger = await RunAsync(("Auth:Phone:Enabled", "true"));

        logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
    }

    [Theory]
    [InlineData("true", "true")]
    [InlineData("false", "false")]
    [InlineData("false", "true")]
    public async Task Any_other_combination_stays_silent(string phone, string sms)
    {
        var logger = await RunAsync(("Auth:Phone:Enabled", phone), ("Notifications:Sms:Enabled", sms));

        logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Nothing_configured_stays_silent()
    {
        var logger = await RunAsync();

        logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public void AddSms_registers_the_check_to_run_when_the_host_starts()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        NotificationsModule.AddSms(builder.Services, builder.Configuration);
        using var host = builder.Build();

        host.Services.GetServices<IHostedService>().OfType<PhoneWithoutSmsCheck>().ShouldHaveSingleItem();
    }
}
