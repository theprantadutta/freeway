namespace Freeway.Infrastructure.Services;

/// <summary>
/// Arithmetic for the owner-entered credit balance, kept free of the database so it
/// can be tested on its own.
/// </summary>
public static class CreditBalanceMath
{
    /// <summary>
    /// What is left now: the reading, plus renewals that landed after it, minus what
    /// Freeway has counted since it.
    /// </summary>
    public static decimal Left(decimal reading, decimal renewalsSince, decimal spentSince) =>
        reading + renewalsSince - spentSince;

    /// <summary>The credit stops being used once what is left is at or below the floor.</summary>
    public static bool AtFloor(decimal left, decimal floor) => left <= floor;

    /// <summary>What may still be spent before the floor: never negative.</summary>
    public static decimal AboveFloor(decimal left, decimal floor) => Math.Max(0, left - floor);

    /// <summary>The "running low" email is due once what is left is at or below the warning line.</summary>
    public static bool WarningDue(decimal left, decimal warnAt, decimal floor) => left <= Math.Max(warnAt, floor);
}
