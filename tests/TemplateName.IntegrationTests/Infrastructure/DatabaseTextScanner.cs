using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TemplateName.Modules.Auth.Infrastructure.Persistence;

namespace TemplateName.IntegrationTests.Infrastructure;

/// <summary>Finds a secret that leaked into the database: scans every text column of every table of the test database.</summary>
internal static partial class DatabaseTextScanner
{
    /// <summary>
    /// Every <c>schema.table.column</c> of the test database (every module's schema) whose text holds one of <paramref name="values"/>,
    /// ignoring case. The values are letters, digits, <c>-</c>, <c>+</c> and <c>/</c>, none of which is a <c>LIKE</c> wildcard.
    /// Each module's <c>__EFMigrationsHistory</c> is skipped: it holds migration ids, whose timestamps a random code can match.
    /// </summary>
    internal static async Task<List<string>> ColumnsContainingAsync(
        IServiceProvider services,
        IReadOnlyList<string> values,
        CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var connection = scope.ServiceProvider.GetRequiredService<AuthDbContext>().Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        var hits = new List<string>();
        foreach (var (schema, table, column) in await TextColumnsAsync(connection, cancellationToken))
        {
            await using var command = connection.CreateCommand();
            var conditions = values.Select((_, index) => $"CAST([{column}] AS nvarchar(max)) LIKE @p{index}");
            command.CommandText = $"SELECT COUNT_BIG(*) FROM [{schema}].[{table}] WHERE {string.Join(" OR ", conditions)}";
            AddParameters(command, values);

            if ((long)(await command.ExecuteScalarAsync(cancellationToken))! > 0)
            {
                hits.Add($"{schema}.{table}.{column}");
            }
        }

        return hits;
    }

    /// <summary>
    /// Like <see cref="ColumnsContainingAsync"/>, for a short random code (the 6 digits of a phone code): a column is reported only when the
    /// code is a token of its own there (<see cref="ContainsToken"/>), not when its digits sit inside a GUID, a timestamp or a JSON escape.
    /// The substring scan reported such a coincidence about once in tens of thousands of runs (the outbox content, the migration ids);
    /// a leak writes the code as a token. The rows that contain the digits at all are read and judged here, a handful at most.
    /// </summary>
    internal static async Task<List<string>> ColumnsContainingTokenAsync(
        IServiceProvider services,
        IReadOnlyList<string> values,
        CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var connection = scope.ServiceProvider.GetRequiredService<AuthDbContext>().Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        var hits = new List<string>();
        foreach (var (schema, table, column) in await TextColumnsAsync(connection, cancellationToken))
        {
            await using var command = connection.CreateCommand();
            var conditions = values.Select((_, index) => $"CAST([{column}] AS nvarchar(max)) LIKE @p{index}");
            command.CommandText = $"SELECT CAST([{column}] AS nvarchar(max)) FROM [{schema}].[{table}] WHERE {string.Join(" OR ", conditions)}";
            AddParameters(command, values);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var text = reader.GetString(0);
                if (values.Any(value => ContainsToken(text, value)))
                {
                    hits.Add($"{schema}.{table}.{column}");
                    break;
                }
            }
        }

        return hits;
    }

    /// <summary>
    /// Whether <paramref name="text"/> holds <paramref name="value"/> as a token of its own: not part of a longer run of letters or digits,
    /// after the JSON escapes are decoded (<c>"</c> and <c>\"</c> become a quote, so a code inside a nested JSON string sits between
    /// quotes and not between digits). Ignores case.
    /// </summary>
    internal static bool ContainsToken(string text, string value)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrEmpty(value);

        var decoded = EscapedQuote().Replace(
            UnicodeEscape().Replace(text, match => ((char)int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString()),
            "\"");

        return Regex.IsMatch(decoded, $"(?<![0-9A-Za-z]){Regex.Escape(value)}(?![0-9A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    [GeneratedRegex(@"\\u([0-9A-Fa-f]{4})")]
    private static partial Regex UnicodeEscape();

    [GeneratedRegex(@"\\""")]
    private static partial Regex EscapedQuote();

    // Every text column of every base table except the migration history, and the two columns every scan must be able to see.
    private static async Task<List<(string Schema, string Table, string Column)>> TextColumnsAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var columns = new List<(string Schema, string Table, string Column)>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = """
                SELECT c.TABLE_SCHEMA, c.TABLE_NAME, c.COLUMN_NAME
                FROM INFORMATION_SCHEMA.COLUMNS AS c
                INNER JOIN INFORMATION_SCHEMA.TABLES AS t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
                WHERE t.TABLE_TYPE = 'BASE TABLE' AND c.DATA_TYPE IN ('char', 'varchar', 'nchar', 'nvarchar', 'text', 'ntext', 'xml')
                  AND t.TABLE_NAME <> '__EFMigrationsHistory'
                """;
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        columns.ShouldContain(column => column.Schema == "auth" && column.Table == "AuthAuditLogs" && column.Column == "Details");
        columns.ShouldContain(column => column.Schema == "auth" && column.Table == "OutboxMessages" && column.Column == "Content");

        return columns;
    }

    private static void AddParameters(DbCommand command, IReadOnlyList<string> values)
    {
        for (var index = 0; index < values.Count; index++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = $"@p{index}";
            parameter.Value = $"%{values[index]}%";
            command.Parameters.Add(parameter);
        }
    }
}
