using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Freeway.Domain.Interfaces;

namespace Freeway.Infrastructure.Services;

/// <summary>
/// Reads when a 429 is worth retrying. Every upstream says it differently: a Retry-After
/// header, a field in the body, or a sentence.
/// </summary>
internal static partial class RateLimitHints
{
    public static RateLimitHint? Read(HttpResponseMessage response, string? body, DateTimeOffset? now = null)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
        {
            return null;
        }

        body ??= "";
        var utcNow = now ?? DateTimeOffset.UtcNow;

        // Groq: this request wants more tokens than the model allows per minute.
        // Waiting does not help it, and the next, smaller one is fine.
        if (body.Contains("Request too large", StringComparison.OrdinalIgnoreCase))
        {
            return new RateLimitHint(TimeSpan.Zero);
        }

        // OpenRouter counts every free model against one allowance for the account.
        var accountWide = body.Contains("free-models-per-", StringComparison.OrdinalIgnoreCase);

        var wait = FromBody(body, utcNow) ?? FromHeader(response, utcNow);
        return new RateLimitHint(wait is { } w && w <= TimeSpan.Zero ? null : wait, accountWide);
    }

    private static TimeSpan? FromHeader(HttpResponseMessage response, DateTimeOffset now) =>
        response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - now,
            _ => null
        };

    private static TimeSpan? FromBody(string body, DateTimeOffset now)
    {
        // OpenRouter: "X-RateLimit-Reset":"1797638400000", in Unix milliseconds.
        if (ResetAt().Match(body) is { Success: true } reset &&
            long.TryParse(reset.Groups[1].Value, out var ms))
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms) - now;
        }

        // Gemini: "Please retry in 7h59m33.1s". Groq: "Please try again in 14m24s".
        if (RetryIn().Match(body) is { Success: true } retry)
        {
            return TimeSpan.FromHours(Number(retry.Groups["h"])) +
                   TimeSpan.FromMinutes(Number(retry.Groups["m"])) +
                   TimeSpan.FromSeconds(Number(retry.Groups["s"])) +
                   TimeSpan.FromMilliseconds(Number(retry.Groups["ms"]));
        }

        return null;
    }

    private static double Number(Group group) =>
        group.Success ? double.Parse(group.Value, CultureInfo.InvariantCulture) : 0;

    [GeneratedRegex("\"X-RateLimit-Reset\"\\s*:\\s*\"?(\\d{13})\\b", RegexOptions.IgnoreCase)]
    private static partial Regex ResetAt();

    [GeneratedRegex(
        @"(?:retry|try again) in (?=\d)(?:(?<h>\d{1,4})h)?(?:(?<m>\d{1,4})m(?!s))?(?:(?<s>\d{1,6}(?:\.\d+)?)s)?(?:(?<ms>\d{1,6}(?:\.\d+)?)ms)?",
        RegexOptions.IgnoreCase)]
    private static partial Regex RetryIn();
}
