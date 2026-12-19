namespace Freeway.Domain.Interfaces;

/// <summary>What an upstream said about its own rate limit when it refused with a 429.</summary>
/// <param name="RetryAfter">
/// How long until it is worth asking again. Null when the upstream did not say; zero when
/// the refusal was about this one request (too large), so the next may well succeed.
/// </param>
/// <param name="AccountWide">The limit covers every model at that provider, not just this one.</param>
public sealed record RateLimitHint(TimeSpan? RetryAfter, bool AccountWide = false);
