using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TemplateName.Modules.Auth.Domain.Audit;
using TemplateName.Modules.Auth.Infrastructure.Persistence;

namespace TemplateName.IntegrationTests.Infrastructure;

/// <summary>The scanner reports where a secret was stored, never the migration history that every module's schema carries.</summary>
public sealed class DatabaseTextScannerTests(IntegrationTestWebAppFactory factory) : IntegrationTestBase(factory)
{
    [Fact]
    public async Task A_value_found_only_in_a_migration_id_is_not_reported()
    {
        string migrationId;
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            migrationId = (await scope.ServiceProvider.GetRequiredService<AuthDbContext>().Database.GetAppliedMigrationsAsync(Ct)).First();
        }

        // The timestamp of a migration ID: the digits a random six-digit code can collide with.
        var timestamp = migrationId[..14];

        (await DatabaseTextScanner.ColumnsContainingAsync(Factory.Services, [timestamp], Ct)).ShouldBeEmpty();
    }

    // The point of the token scan is to keep catching a real leak: a code written into a column as a token of its own.
    [Fact]
    public async Task The_token_scan_reports_a_code_written_as_a_token()
    {
        await SeedAuditDetailsAsync("""{"Code":"042137"}""");

        (await DatabaseTextScanner.ColumnsContainingTokenAsync(Factory.Services, ["042137"], Ct)).ShouldBe(["auth.AuthAuditLogs.Details"]);
    }

    [Fact]
    public async Task The_token_scan_reports_a_code_inside_a_nested_json_string()
    {
        // System.Text.Json writes the quotes of a nested JSON string as ": the code then sits between escapes, not between spaces.
        await SeedAuditDetailsAsync("""{"Changes":"{"Code":"042137"}"}""");

        (await DatabaseTextScanner.ColumnsContainingTokenAsync(Factory.Services, ["042137"], Ct)).ShouldBe(["auth.AuthAuditLogs.Details"]);
    }

    [Fact]
    public async Task The_token_scan_ignores_the_same_digits_inside_a_longer_run_that_the_substring_scan_reports()
    {
        await SeedAuditDetailsAsync("""{"Id":"9042137","At":"2026-12-02T04:21:37.0421370+00:00"}""");

        (await DatabaseTextScanner.ColumnsContainingTokenAsync(Factory.Services, ["042137"], Ct)).ShouldBeEmpty();
        (await DatabaseTextScanner.ColumnsContainingAsync(Factory.Services, ["042137"], Ct)).ShouldContain("auth.AuthAuditLogs.Details");
    }

    private async Task SeedAuditDetailsAsync(string details)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        context.Add(AuthAuditLog.Create(AuthAuditEvents.LoginSucceeded, succeeded: true, Factory.Time.GetUtcNow(), details: details));
        await context.SaveChangesAsync(Ct);
    }
}
