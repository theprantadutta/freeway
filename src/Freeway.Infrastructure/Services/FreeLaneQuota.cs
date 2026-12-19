using Freeway.Domain.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeway.Infrastructure.Services;

public class FreeLaneQuota : IFreeLaneQuota
{
    public const int DefaultDailyLimit = 300;

    private readonly IAppDbContext _db;
    private readonly IDateTimeService _clock;
    private readonly ILogger<FreeLaneQuota> _logger;

    public FreeLaneQuota(IAppDbContext db, IDateTimeService clock, ILogger<FreeLaneQuota> logger)
    {
        _db = db;
        _clock = clock;
        _logger = logger;
    }

    public async Task<string?> LimitReachedAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        var defaultLimit = Environment.GetEnvironmentVariable("FREE_LANE_DAILY_LIMIT");
        var projectLimits = Environment.GetEnvironmentVariable("FREE_LANE_PROJECT_LIMITS");

        try
        {
            var name = await _db.Projects
                .Where(p => p.Id == projectId)
                .Select(p => p.Name)
                .FirstOrDefaultAsync(cancellationToken);

            if (LimitFor(defaultLimit, projectLimits, projectId, name) is not { } limit)
            {
                return null;
            }

            var today = _clock.UtcNow.Date;
            var used = await _db.UsageLogs.CountAsync(
                l => l.ProjectId == projectId && l.ModelType == "free" && l.Success && l.CreatedAt >= today,
                cancellationToken);

            if (used < limit)
            {
                return null;
            }

            _logger.LogInformation("Free request refused: {Project} has used its {Limit} for today", name, limit);
            return $"This project has used its {limit} free requests for today. The count resets at 00:00 UTC. " +
                   "For more than that, request \"paid:low\".";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The limit is a guard, not a dependency: failing to count must not stop chats.
            _logger.LogError(ex, "Could not check the free-lane limit for project {ProjectId}", projectId);
            return null;
        }
    }

    /// <summary>
    /// The daily limit for a project: its own entry in FREE_LANE_PROJECT_LIMITS
    /// ("atlas:100,quotely:0", by name or id), else FREE_LANE_DAILY_LIMIT. Null for no
    /// limit, which is what a FREE_LANE_DAILY_LIMIT of 0 means. A project's own 0 keeps it
    /// out of the free lane altogether.
    /// </summary>
    public static int? LimitFor(string? defaultLimit, string? projectLimits, Guid projectId, string? projectName)
    {
        if (CreditBudgetMath.CapFor(CreditBudgetMath.ParseCaps(projectLimits), projectId, projectName) is { } own)
        {
            return (int)Math.Min(own, int.MaxValue);
        }

        var limit = int.TryParse(defaultLimit, out var n) && n >= 0 ? n : DefaultDailyLimit;
        return limit == 0 ? null : limit;
    }
}
