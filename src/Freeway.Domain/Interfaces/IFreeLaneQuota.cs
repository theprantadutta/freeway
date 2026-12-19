namespace Freeway.Domain.Interfaces;

/// <summary>
/// Each project's daily share of the free lane. The free quotas behind it belong to the
/// whole gateway, so without a share one project's batch job empties them for everyone.
/// </summary>
public interface IFreeLaneQuota
{
    /// <summary>
    /// Why this project may not use the free lane right now, or null when it may. Counts
    /// answered free requests since 00:00 UTC.
    /// </summary>
    Task<string?> LimitReachedAsync(Guid projectId, CancellationToken cancellationToken = default);
}
