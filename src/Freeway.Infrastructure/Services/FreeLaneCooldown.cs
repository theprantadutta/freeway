using Freeway.Domain.Interfaces;

namespace Freeway.Infrastructure.Services;

/// <summary>
/// The free lane's use of the cooldown cache: a provider whose free quota is used up is
/// left alone until it resets, rather than asked again by every request. Keys carry a
/// "free:" prefix so nothing parked here ever affects a paid lane.
/// </summary>
internal static class FreeLaneCooldown
{
    public static bool IsFreeParked(this IModelCooldownCache cache, string provider, string modelId) =>
        cache.IsRateLimited(Account(provider)) || cache.IsRateLimited(Model(provider, modelId));

    public static void ParkFree(this IModelCooldownCache cache, string provider, string modelId, RateLimitHint? hint) =>
        cache.MarkRateLimited(
            hint is { AccountWide: true } ? Account(provider) : Model(provider, modelId),
            hint?.RetryAfter);

    public static void ClearFree(this IModelCooldownCache cache, string provider, string modelId)
    {
        cache.Clear(Account(provider));
        cache.Clear(Model(provider, modelId));
    }

    private static string Account(string provider) => $"free:{provider}";
    private static string Model(string provider, string modelId) => $"free:{provider}/{modelId}";
}
