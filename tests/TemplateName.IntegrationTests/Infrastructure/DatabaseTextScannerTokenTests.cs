namespace TemplateName.IntegrationTests.Infrastructure;

/// <summary>
/// A 6-digit code is a short random number, and the database holds long runs of digits and hex that are not it: GUIDs, timestamps,
/// JSON escapes (<c>"</c> glued to a number). A substring scan for the code therefore reports a leak about once in tens of thousands
/// of runs (<c>auth.OutboxMessages.Content</c>, the migration ids). A leak writes the code as a token of its own, so the token scan matches
/// the code only when it is not part of a longer run of letters or digits, after the JSON escapes are decoded (a code inside a nested JSON
/// string sits between <c>"</c> escapes).
/// </summary>
public sealed class DatabaseTextScannerTokenTests
{
    [Theory]
    [InlineData("042137")]
    [InlineData("""{"Code":"042137"}""")]
    [InlineData("Your code is 042137.")]
    [InlineData("code=042137&next=1")]
    [InlineData("""{"Changes":"{"Code":"042137"}"}""")]
    [InlineData("""{"Changes":"{\"Code\":\"042137\"}"}""")]
    public void A_code_written_as_a_token_is_found(string text) => DatabaseTextScanner.ContainsToken(text, "042137").ShouldBeTrue();

    [Theory]
    [InlineData("x 9042137 y")]
    [InlineData("0421370")]
    [InlineData("a042137b")]
    [InlineData("""{"Id":"6a042137b9-0c2e"}""")]
    [InlineData("2026-12-02T04:21:37.0421370+00:00")]
    [InlineData("no digits at all")]
    public void Digits_that_merely_contain_the_code_are_not_a_leak(string text) => DatabaseTextScanner.ContainsToken(text, "042137").ShouldBeFalse();

    [Fact]
    public void An_escape_glued_to_a_number_is_not_the_code()
    {
        // The real coincidence: System.Text.Json writes a quote inside a nested string as ", so "46 reads as the digits 002246.
        DatabaseTextScanner.ContainsToken("""{"Changes":"{"Count":"46}"}""", "002246").ShouldBeFalse();
    }
}
