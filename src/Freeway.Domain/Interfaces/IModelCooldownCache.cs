namespace Freeway.Domain.Interfaces;

/// <summary>
/// Tracks models that recently returned a rate-limit (429) response so the fallback
/// chain can skip them for a short cooldown window instead of re-hitting a known-throttled
/// model on every request.
/// </summary>
public interface IModelCooldownCache
{
    /// <summary>Marks a model as rate-limited, starting its cooldown window.</summary>
    void MarkRateLimited(string modelId);

    /// <summary>
    /// Marks an entry as rate-limited for as long as the upstream asked. With no time given
    /// the wait doubles each time it is refused again, up to an hour. Zero parks nothing.
    /// </summary>
    void MarkRateLimited(string modelId, TimeSpan? retryAfter);

    /// <summary>Forgets an entry that has answered again.</summary>
    void Clear(string modelId);

    /// <summary>Returns true if the model is currently within its cooldown window.</summary>
    bool IsRateLimited(string modelId);
}
