using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Freeway.Domain.Entities;
using Freeway.Domain.Interfaces;
using Freeway.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace Freeway.Infrastructure.Providers;

/// <summary>
/// OpenRouter provider - used as PAID fallback only when all free providers fail.
/// Uses cheapest available paid model.
/// </summary>
public class OpenRouterProvider : BaseAiProvider, IModelFetcher
{
    public string ProviderName => Name;
    public bool CanFetch => IsEnabled;
    private readonly string _apiKey;
    private readonly IModelCacheService _modelCacheService;

    public override string Name => "openrouter";
    public override string DisplayName => "OpenRouter (Paid Fallback)";
    public override bool IsFreeProvider => false; // This is the paid fallback
    public override string DefaultModelId => ""; // Will be resolved from model cache
    protected override string ApiKey => _apiKey;

    public OpenRouterProvider(
        HttpClient httpClient,
        ILogger<OpenRouterProvider> logger,
        IModelCacheService modelCacheService) : base(httpClient, logger)
    {
        _apiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") ?? "";
        _modelCacheService = modelCacheService;
    }

    public override async Task<ChatCompletionResult> CreateChatCompletionAsync(
        string modelId,
        List<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(CompletionTimeout));

            var model = ResolveModel(modelId);
            var request = BuildRequest(model, messages, options);

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions");
            httpRequest.Headers.Add("Authorization", $"Bearer {_apiKey}");
            AddAttribution(httpRequest);
            httpRequest.Content = JsonContent.Create(request, options: JsonOptions);

            var response = await HttpClient.SendAsync(httpRequest, cts.Token);
            stopwatch.Stop();

            var responseContent = await response.Content.ReadAsStringAsync(cts.Token);

            if (!response.IsSuccessStatusCode)
            {
                Logger.LogError("OpenRouter API error: {StatusCode} - {Content}", response.StatusCode, responseContent);
                return CreateErrorResult(
                    $"OpenRouter API error: {response.StatusCode}",
                    (int)stopwatch.ElapsedMilliseconds,
                    (int)response.StatusCode,
                    RateLimitHints.Read(response, responseContent));
            }

            var openRouterResponse = JsonSerializer.Deserialize<OpenRouterChatResponse>(responseContent, JsonOptions);

            if (openRouterResponse == null)
            {
                return CreateErrorResult("Failed to parse OpenRouter response", (int)stopwatch.ElapsedMilliseconds);
            }

            return CreateSuccessResult(
                id: openRouterResponse.Id ?? $"openrouter-{Guid.NewGuid():N}",
                model: openRouterResponse.Model ?? model,
                choices: openRouterResponse.Choices?.Select(c => new ChatCompletionChoice
                {
                    Index = c.Index,
                    Message = new ChatMessage
                    {
                        Role = c.Message?.Role ?? "assistant",
                        Content = c.Message?.Content ?? ""
                    },
                    FinishReason = c.FinishReason
                }).ToList() ?? new List<ChatCompletionChoice>(),
                usage: new ChatCompletionUsage
                {
                    PromptTokens = openRouterResponse.Usage?.PromptTokens ?? 0,
                    CompletionTokens = openRouterResponse.Usage?.CompletionTokens ?? 0,
                    TotalTokens = openRouterResponse.Usage?.TotalTokens ?? 0
                },
                responseTimeMs: (int)stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return CreateErrorResult("Request timed out", (int)stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            Logger.LogError(ex, "OpenRouter API request failed");
            return CreateErrorResult(ex.Message, (int)stopwatch.ElapsedMilliseconds);
        }
    }

    public override Task<ChatCompletionStream> StreamChatCompletionAsync(
        string modelId,
        List<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = ResolveModel(modelId);

        // OpenRouter always ends a stream with a usage chunk, so nothing extra is asked for.
        return StreamOpenAiCompatibleAsync(
            "https://openrouter.ai/api/v1/chat/completions",
            model,
            BuildRequest(model, messages, options),
            "OpenRouter",
            requestUsage: false,
            cancellationToken,
            AddAttribution);
    }

    /// <summary>The requested model, or the selected paid model when none was named.</summary>
    private string ResolveModel(string modelId)
    {
        if (!string.IsNullOrEmpty(modelId))
        {
            return modelId;
        }

        var selectedPaidModel = _modelCacheService.GetSelectedPaidModel();
        return selectedPaidModel?.Id ?? "openai/gpt-4o-mini"; // Default to GPT-4o-mini if not configured
    }

    private static OpenRouterChatRequest BuildRequest(string model, List<ChatMessage> messages, ChatCompletionOptions? options) => new()
    {
        Model = model,
        Messages = messages.Select(m => new OpenRouterMessage { Role = m.Role, Content = m.Content }).ToList(),
        Temperature = options?.Temperature,
        MaxTokens = options?.MaxTokens,
        TopP = options?.TopP,
        FrequencyPenalty = options?.FrequencyPenalty,
        PresencePenalty = options?.PresencePenalty,
        Stop = options?.Stop,
        Reasoning = options?.Reasoning
    };

    private static void AddAttribution(HttpRequestMessage request)
    {
        request.Headers.Add("HTTP-Referer", "https://freeway.pranta.dev");
        request.Headers.Add("X-Title", "Freeway");
    }

    public async Task<ProviderModelListResult> FetchModelsAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            var response = await HttpClient.GetAsync("https://openrouter.ai/api/v1/models", cts.Token);
            stopwatch.Stop();

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cts.Token);
                Logger.LogError("OpenRouter models API error: {StatusCode} - {Content}", response.StatusCode, errorContent);
                return ProviderModelListResult.CreateError(
                    $"API returned {response.StatusCode}: {errorContent}",
                    (int)stopwatch.ElapsedMilliseconds,
                    (int)response.StatusCode);
            }

            var content = await response.Content.ReadAsStringAsync(cts.Token);
            var modelsResponse = JsonSerializer.Deserialize<OpenRouterModelsResponse>(content, JsonOptions);

            var models = modelsResponse?.Data?
                .Where(m => m.Id != null)
                .Select(m => new ProviderModelInfo
                {
                    Id = m.Id!,
                    Name = m.Name ?? m.Id!,
                    ProviderName = Name,
                    Description = m.Description,
                    ContextLength = m.ContextLength,
                    CreatedAt = m.Created.HasValue
                        ? DateTimeOffset.FromUnixTimeSeconds(m.Created.Value).UtcDateTime
                        : null,
                    IsAvailable = true
                })
                .ToList() ?? new List<ProviderModelInfo>();

            Logger.LogInformation("Fetched {Count} models from OpenRouter", models.Count);
            return ProviderModelListResult.CreateSuccess(models, (int)stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return ProviderModelListResult.CreateError("Request timed out", (int)stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            Logger.LogError(ex, "Failed to fetch OpenRouter models");
            return ProviderModelListResult.CreateError(ex.Message, (int)stopwatch.ElapsedMilliseconds);
        }
    }

    // Models endpoint DTOs
    private class OpenRouterModelsResponse
    {
        public List<OpenRouterModelData>? Data { get; set; }
    }

    private class OpenRouterModelData
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public int? ContextLength { get; set; }
        public long? Created { get; set; }
    }

    // OpenRouter-specific DTOs
    private class OpenRouterChatRequest
    {
        public string Model { get; set; } = string.Empty;
        public List<OpenRouterMessage> Messages { get; set; } = new();
        public double? Temperature { get; set; }
        public int? MaxTokens { get; set; }
        public double? TopP { get; set; }
        public double? FrequencyPenalty { get; set; }
        public double? PresencePenalty { get; set; }
        public List<string>? Stop { get; set; }
        public bool Stream { get; set; }
        public ReasoningOptions? Reasoning { get; set; }
    }

    private class OpenRouterMessage
    {
        public string Role { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
    }

    private class OpenRouterChatResponse
    {
        public string? Id { get; set; }
        public string? Model { get; set; }
        public long Created { get; set; }
        public List<OpenRouterChoice>? Choices { get; set; }
        public OpenRouterUsage? Usage { get; set; }
    }

    private class OpenRouterChoice
    {
        public int Index { get; set; }
        public OpenRouterMessage? Message { get; set; }
        public string? FinishReason { get; set; }
    }

    private class OpenRouterUsage
    {
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public int TotalTokens { get; set; }
    }
}
