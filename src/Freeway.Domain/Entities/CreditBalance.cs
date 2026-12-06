using Freeway.Domain.Common;

namespace Freeway.Domain.Entities;

/// <summary>
/// The real credit balance, as the owner read it off the provider's billing page.
///
/// The provider will not report the balance to an individual account, so the owner
/// enters it from the dashboard now and then. Between readings Freeway subtracts
/// what it has counted since <see cref="AsOf"/> (and, if configured, adds each
/// monthly renewal), and stops using the credit once what is left reaches the floor.
/// The latest row is the one in force; older rows are kept as a history of readings.
/// While there is no row, the per-cycle rule applies instead (grant × stop-at share).
/// </summary>
public class CreditBalance : BaseEntity
{
    public string Provider { get; set; } = string.Empty;

    /// <summary>The balance shown by the provider at <see cref="AsOf"/>.</summary>
    public decimal AmountUsd { get; set; }

    public DateTime AsOf { get; set; }

    public string? Note { get; set; }

    /// <summary>When the "running low" email went out for this reading, once.</summary>
    public DateTime? WarnedAt { get; set; }

    /// <summary>When the "switched away at the floor" email went out for this reading, once.</summary>
    public DateTime? FloorNoticeAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
