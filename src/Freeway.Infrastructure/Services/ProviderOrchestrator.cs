using System.Globalization;
using Freeway.Domain.Entities;
using Freeway.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace Freeway.Infrastructure.Services;

public class ProviderOrchestrator : IProviderOrchestrator
{
    private readonly IEnumerable<IAiProvider> _providers;
    private readonly IProviderBenchmarkCache _benchmarkCache;
    private readonly IProviderModelCache _providerModelCache;
    private readonly IModelCacheService _modelCacheService;
    private readonly IModelCooldownCache _cooldown;
    private readonly ILogger<ProviderOrchestrator> _logger;

    // Retry configuration
    private static readonly int[] RetryDelaysMs = [500, 1000];
    private const int MaxRetries = 2;

    public ProviderOrchestrator(
        IEnumerable<IAiProvider> providers,
        IProviderBenchmarkCache benchmarkCache,
        IProviderModelCache providerModelCache,
        IModelCacheService modelCacheService,
        IModelCooldownCache cooldown,
        ILogger<ProviderOrchestrator> logger)
    {
        _providers = providers;
        _benchmarkCache = benchmarkCache;
        _providerModelCache = providerModelCache;
        _modelCacheService = modelCacheService;
        _cooldown = cooldown;
        _logger = logger;
    }

    public Task<ChatCompletionResult> ExecuteWithFallbackAsync(
        List<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(
            (provider, modelId, reasoning) => provider.CreateChatCompletionAsync(
                modelId, messages, WithReasoning(options, reasoning), cancellationToken),
            result => result,
            failure => failure,
            cancellationToken);
    }

    public Task<ChatCompletionStream> StreamWithFallbackAsync(
        List<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // A stream counts as succeeding once its first delta is in, so everything
        // below -- retries, skipping on 429, the free-only guard -- applies unchanged
        // up to that point. After it the caller has the answer underway, and there is
        // nothing left to fall back from.
        return RunAsync(
            (provider, modelId, reasoning) => provider.StreamChatCompletionAsync(
                modelId, messages, WithReasoning(options, reasoning), cancellationToken),
            stream => stream.Result,
            ChatCompletionStream.Failed,
            cancellationToken);
    }

    /// <summary>
    /// The fallback walk, shared by the two forms of call. <paramref name="outcome"/>
    /// reads how an attempt went; <paramref name="fail"/> wraps the final failure in
    /// whatever the caller expects back.
    /// </summary>
    private async Task<T> RunAsync<T>(
        Func<IAiProvider, string, ReasoningOptions?, Task<T>> call,
        Func<T, ChatCompletionResult> outcome,
        Func<ChatCompletionResult, T> fail,
        CancellationToken cancellationToken)
    {
        var providersDict = _providers.ToDictionary(p => p.Name, p => p);
        var rankedProviders = _benchmarkCache.GetRankedProviders();
        var errors = new List<string>();

        // Try free providers first (in ranked order)
        foreach (var providerName in rankedProviders)
        {
            if (!providersDict.TryGetValue(providerName, out var provider))
                continue;

            if (!provider.IsEnabled)
            {
                _logger.LogDebug("Skipping {Provider}: not configured", providerName);
                continue;
            }

            if (!provider.IsFreeProvider)
                continue; // Skip paid providers in this loop

            // Get best model from cache, fallback to provider default if cache empty
            var modelId = _providerModelCache.GetBestModelId(providerName);
            if (string.IsNullOrEmpty(modelId))
            {
                _logger.LogWarning("No models cached for {Provider}, skipping", providerName);
                continue;
            }

            if (_cooldown.IsFreeParked(providerName, modelId))
            {
                errors.Add($"{provider.DisplayName}: rate limited, skipped until its limit resets");
                continue;
            }

            _logger.LogDebug("Using model {Model} for {Provider}", modelId, providerName);
            var attempt = await TryProviderWithRetryAsync(
                provider, modelId, (p, m) => call(p, m, null), outcome, cancellationToken);
            var result = RejectEmpty(outcome(attempt));

            if (result.Success)
            {
                _logger.LogInformation("Request succeeded with {Provider} using model {Model}", providerName, modelId);
                _benchmarkCache.AddBenchmarkResult(providerName, result.ResponseTimeMs, true);
                _cooldown.ClearFree(providerName, modelId);

                // These are the providers' own free tiers, billed in quota rather than
                // money. Recording that explicitly keeps a real zero distinguishable
                // from a cost we simply never worked out.
                result.CostUsd = 0m;
                result.CostSource = "free_tier";
                return attempt;
            }

            errors.Add($"{provider.DisplayName}: {result.ErrorMessage}");

            // A used-up quota is not poor health. Counting it would keep the provider at
            // the back of the ranking long after the quota has reset.
            if (result.HttpStatusCode == 429)
                _cooldown.ParkFree(providerName, modelId, result.RateLimit);
            else
                _benchmarkCache.AddBenchmarkResult(providerName, result.ResponseTimeMs, false);
        }

        // Last free rung: OpenRouter's own zero-cost models. These are fetched and
        // ranked on every refresh but were never actually reachable, because the loop
        // above only considers providers flagged IsFreeProvider and OpenRouter is not
        // one. That left the "selected free model" shown on the dashboard purely
        // decorative, and threw away a couple of dozen usable free models.
        if (providersDict.TryGetValue("openrouter", out var openRouter) && openRouter.IsEnabled)
        {
            var candidates = BuildOpenRouterFreeCandidates();
            if (candidates.Count == 0)
                errors.Add("openrouter: no free model is available right now");

            foreach (var candidate in candidates)
            {
                // The one before may have used up the allowance they all share.
                if (_cooldown.IsFreeParked(openRouter.Name, candidate.Id))
                    continue;

                _logger.LogDebug("Trying OpenRouter free model {Model}", candidate.Id);

                // One try each: another model is a better bet than the same one again.
                var attempt = await call(openRouter, candidate.Id, candidate.LeastReasoning);
                var result = RejectEmpty(outcome(attempt));

                if (result.Success)
                {
                    _logger.LogInformation(
                        "Request succeeded with OpenRouter free model {Model}", candidate.Id);
                    _cooldown.ClearFree(openRouter.Name, candidate.Id);

                    // If OpenRouter reported what it billed, keep that: it should be
                    // zero here, and if it ever is not, that must be visible rather
                    // than overwritten with an assumption.
                    //
                    // A stream learns the billed amount from its last chunk, after this
                    // runs, and that figure overwrites the assumption made here.
                    if (result.CostSource is null)
                    {
                        result.CostUsd = 0m;
                        result.CostSource = "free_tier";
                    }
                    return attempt;
                }

                errors.Add($"openrouter/{candidate.Id}: {result.ErrorMessage}");

                // Rest a model that is limited, down, gone or answering with nothing, so the
                // next request starts with one that works. Other 4xx are about the request.
                if (result.HttpStatusCode is null or 402 or 403 or 404 or 429 or >= 500 &&
                    !cancellationToken.IsCancellationRequested)
                    _cooldown.ParkFree(openRouter.Name, candidate.Id, result.RateLimit);
            }
        }

        // Deliberately no paid fallback here.
        //
        // This used to fall through to a paid OpenRouter model when every free
        // provider failed. The request succeeded, but it was still logged as "free"
        // with a cost of zero, so real spend became invisible. A lane called "free"
        // must never produce a bill; callers that want a paid model ask for one with
        // "paid" or "paid:<tier>".
        _logger.LogError("All free providers failed. Errors: {Errors}", string.Join("; ", errors));

        return fail(new ChatCompletionResult
        {
            Success = false,
            ErrorMessage =
                $"No free provider could serve this request: {string.Join("; ", errors)}. " +
                "Retry shortly, or request \"paid:low\" to use a paid model.",
            HttpStatusCode = 503,
            ProviderName = "orchestrator",
            CostUsd = 0m,
            CostSource = "free_tier"
        });
    }

    /// <summary>
    /// The zero-cost OpenRouter models to try, admin-selected one first then the rest
    /// by rank. Every candidate is re-checked for being genuinely free: this rung must
    /// never be able to produce a charge, whatever the catalog says.
    /// </summary>
    private List<CachedModel> BuildOpenRouterFreeCandidates()
    {
        var limit = int.TryParse(
            Environment.GetEnvironmentVariable("FREE_LANE_OPENROUTER_COUNT"), out var n) && n >= 0
            ? n
            : 3;

        if (limit == 0) return new List<CachedModel>();

        var candidates = new List<CachedModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(CachedModel? model)
        {
            if (model is null || string.IsNullOrEmpty(model.Id)) return;
            if (!IsGenuinelyFree(model)) return;

            // Ranked by context length, so a single-purpose or music model with a huge
            // window would otherwise sit at the front.
            if (!model.IsGeneralChat) return;
            if (_cooldown.IsFreeParked("openrouter", model.Id)) return;
            if (!seen.Add(model.Id)) return;
            candidates.Add(model);
        }

        Add(_modelCacheService.GetSelectedFreeModel());
        foreach (var model in _modelCacheService.GetFreeModels())
        {
            if (candidates.Count >= limit) break;
            Add(model);
        }

        return candidates;
    }

    /// <summary>
    /// A model only counts as free when both its prices parse to zero. The ":free"
    /// suffix alone is not trusted here, because this is the guard standing between
    /// the free lane and a bill.
    /// </summary>
    private static bool IsGenuinelyFree(CachedModel model)
    {
        return decimal.TryParse(model.PromptPrice, NumberStyles.Float, CultureInfo.InvariantCulture, out var prompt)
               && decimal.TryParse(model.CompletionPrice, NumberStyles.Float, CultureInfo.InvariantCulture, out var completion)
               && prompt == 0m
               && completion == 0m;
    }

    /// <summary>
    /// A finished reply with no text in it is a failure, so the next model gets a turn. An
    /// open stream has no choices yet and is left alone.
    /// </summary>
    private static ChatCompletionResult RejectEmpty(ChatCompletionResult result)
    {
        if (result.Success && result.Choices.Count > 0 &&
            string.IsNullOrWhiteSpace(result.Choices[0].Message.Content))
        {
            result.Success = false;
            result.ErrorMessage = $"returned no text (finish_reason: {result.Choices[0].FinishReason ?? "none"})";
        }

        return result;
    }

    /// <summary>The caller's options with a model's own reasoning setting, unless they chose one.</summary>
    private static ChatCompletionOptions? WithReasoning(ChatCompletionOptions? options, ReasoningOptions? reasoning) =>
        reasoning is null || options?.Reasoning is { Effort: not null } or { MaxTokens: not null }
            ? options
            : new ChatCompletionOptions
            {
                Temperature = options?.Temperature,
                MaxTokens = options?.MaxTokens,
                TopP = options?.TopP,
                FrequencyPenalty = options?.FrequencyPenalty,
                PresencePenalty = options?.PresencePenalty,
                Stop = options?.Stop,
                Stream = options?.Stream ?? false,
                Reasoning = reasoning
            };

    private async Task<T> TryProviderWithRetryAsync<T>(
        IAiProvider provider,
        string modelId,
        Func<IAiProvider, string, Task<T>> call,
        Func<T, ChatCompletionResult> outcome,
        CancellationToken cancellationToken)
    {
        T? lastAttempt = default;

        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            if (attempt > 0)
            {
                var delay = RetryDelaysMs[attempt - 1];
                _logger.LogDebug("Retry {Attempt}/{Max} for {Provider} after {Delay}ms",
                    attempt, MaxRetries, provider.Name, delay);
                await Task.Delay(delay, cancellationToken);
            }

            lastAttempt = await call(provider, modelId);
            var lastResult = outcome(lastAttempt);

            if (lastResult.Success)
                return lastAttempt;

            // Check for rate limit (429) - immediately skip to next provider, no retry
            if (lastResult.HttpStatusCode == 429)
            {
                _logger.LogWarning("{Provider} rate limited (429), skipping to next provider", provider.Name);
                return lastAttempt;
            }

            // Check for client errors (4xx except 429) - skip to next provider, no retry
            if (lastResult.HttpStatusCode >= 400 && lastResult.HttpStatusCode < 500)
            {
                _logger.LogWarning("{Provider} client error ({StatusCode}), skipping to next provider",
                    provider.Name, lastResult.HttpStatusCode);
                return lastAttempt;
            }

            // Server errors (5xx) or timeouts - retry
            _logger.LogWarning("{Provider} error on attempt {Attempt}: {Error}",
                provider.Name, attempt + 1, lastResult.ErrorMessage);
        }

        // The loop always runs at least once, so there is always a last attempt.
        return lastAttempt!;
    }
}
