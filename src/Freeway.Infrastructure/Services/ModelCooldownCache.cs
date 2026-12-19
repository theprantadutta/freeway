using System.Collections.Concurrent;
using Freeway.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace Freeway.Infrastructure.Services;

/// <summary>
/// In-memory cooldown tracker for rate-limited models. When a model returns a 429 it is
/// parked for <c>MODEL_COOLDOWN_SECONDS</c> (default 60s) so the fallback chain skips it
/// until the window expires.
/// </summary>
public class ModelCooldownCache : IModelCooldownCache
{
    private readonly ILogger<ModelCooldownCache> _logger;
    private readonly TimeSpan _cooldown;

    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(24);

    private readonly TimeProvider _time;

    // modelId -> refusals in a row that came without a retry time
    private readonly ConcurrentDictionary<string, int> _refusals = new(StringComparer.OrdinalIgnoreCase);

    // modelId -> UTC time when the cooldown expires
    private readonly ConcurrentDictionary<string, DateTime> _cooldowns = new(StringComparer.OrdinalIgnoreCase);

    public ModelCooldownCache(ILogger<ModelCooldownCache> logger, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _logger = logger;
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("MODEL_COOLDOWN_SECONDS"), out var s) && s > 0
            ? s
            : 60;
        _cooldown = TimeSpan.FromSeconds(seconds);
    }

    public void MarkRateLimited(string modelId)
    {
        if (string.IsNullOrEmpty(modelId))
            return;

        Park(modelId, _cooldown);
    }

    public void MarkRateLimited(string modelId, TimeSpan? retryAfter)
    {
        // Already parked: a request that was in flight at the time, not a new refusal.
        if (string.IsNullOrEmpty(modelId) || retryAfter <= TimeSpan.Zero || IsRateLimited(modelId))
            return;

        if (retryAfter is { } wait)
        {
            _refusals.TryRemove(modelId, out _);
            Park(modelId, wait < MaxWait ? wait : MaxWait);
            return;
        }

        var refusals = _refusals.AddOrUpdate(modelId, 1, (_, n) => Math.Min(n + 1, 10));
        var backoff = _cooldown * Math.Pow(2, refusals - 1);
        Park(modelId, backoff < MaxBackoff ? backoff : MaxBackoff);
    }

    public void Clear(string modelId)
    {
        _cooldowns.TryRemove(modelId, out _);
        _refusals.TryRemove(modelId, out _);
    }

    private void Park(string modelId, TimeSpan wait)
    {
        var expiresAt = _time.GetUtcNow().UtcDateTime.Add(wait);
        _cooldowns[modelId] = expiresAt;
        _logger.LogWarning("Model {Model} put on cooldown until {ExpiresAt:O} after rate limit", modelId, expiresAt);
    }

    public bool IsRateLimited(string modelId)
    {
        if (string.IsNullOrEmpty(modelId) || !_cooldowns.TryGetValue(modelId, out var expiresAt))
            return false;

        if (_time.GetUtcNow().UtcDateTime >= expiresAt)
        {
            // Cooldown elapsed - clean up and treat as available again.
            _cooldowns.TryRemove(modelId, out _);
            return false;
        }

        return true;
    }
}
