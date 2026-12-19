using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Freeway.Domain.Entities;
using Freeway.Domain.Interfaces;
using Freeway.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace Freeway.Infrastructure.Providers;

public class GroqProvider : BaseAiProvider, IModelFetcher
{
    public string ProviderName => Name;
    public bool CanFetch => IsEnabled;
    private readonly string _apiKey;

    public override string Name => "groq";
    public override string DisplayName => "Groq";
    public override bool IsFreeProvider => true;
    public override string DefaultModelId => "openai/gpt-oss-120b";
    protected override string ApiKey => _apiKey;

    public GroqProvider(HttpClient httpClient, ILogger<GroqProvider> logger) : base(httpClient, logger)
    {
        _apiKey = Environment.GetEnvironmentVariable("GROQ_API_KEY") ?? "";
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

            var model = string.IsNullOrEmpty(modelId) ? DefaultModelId : modelId;

            var request = BuildRequest(model, messages, options);

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions");
            httpRequest.Headers.Add("Authorization", $"Bearer {_apiKey}");
            httpRequest.Content = JsonContent.Create(request, options: JsonOptions);

            var response = await HttpClient.SendAsync(httpRequest, cts.Token);
            stopwatch.Stop();

            var responseContent = await response.Content.ReadAsStringAsync(cts.Token);

            if (!response.IsSuccessStatusCode)
            {
                Logger.LogError("Groq API error: {StatusCode} - {Content}", response.StatusCode, responseContent);
                return CreateErrorResult(
                    $"Groq API error: {response.StatusCode}",
                    (int)stopwatch.ElapsedMilliseconds,
                    (int)response.StatusCode,
                    RateLimitHints.Read(response, responseContent));
            }

            var groqResponse = JsonSerializer.Deserialize<GroqResponse>(responseContent, JsonOptions);

            if (groqResponse == null)
            {
                return CreateErrorResult("Failed to parse Groq response", (int)stopwatch.ElapsedMilliseconds);
            }

            return CreateSuccessResult(
                id: groqResponse.Id ?? $"groq-{Guid.NewGuid():N}",
                model: groqResponse.Model ?? model,
                choices: groqResponse.Choices?.Select(c => new ChatCompletionChoice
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
                    PromptTokens = groqResponse.Usage?.PromptTokens ?? 0,
                    CompletionTokens = groqResponse.Usage?.CompletionTokens ?? 0,
                    TotalTokens = groqResponse.Usage?.TotalTokens ?? 0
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
            Logger.LogError(ex, "Groq API request failed");
            return CreateErrorResult(ex.Message, (int)stopwatch.ElapsedMilliseconds);
        }
    }

    public override Task<ChatCompletionStream> StreamChatCompletionAsync(
        string modelId,
        List<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = string.IsNullOrEmpty(modelId) ? DefaultModelId : modelId;
        // Groq reports usage on its last chunk under x_groq, so nothing extra is asked for.
        return StreamOpenAiCompatibleAsync(
            "https://api.groq.com/openai/v1/chat/completions",
            model,
            BuildRequest(model, messages, options),
            "Groq",
            requestUsage: false,
            cancellationToken);
    }

    private static GroqRequest BuildRequest(string model, List<ChatMessage> messages, ChatCompletionOptions? options) => new()
    {
        Model = model,
        Messages = messages.Select(m => new GroqMessage { Role = m.Role, Content = m.Content }).ToList(),
        Temperature = options?.Temperature,
        MaxTokens = options?.MaxTokens,
        TopP = options?.TopP,
        FrequencyPenalty = options?.FrequencyPenalty,
        PresencePenalty = options?.PresencePenalty,
        Stop = options?.Stop
    };

    public async Task<ProviderModelListResult> FetchModelsAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, "https://api.groq.com/openai/v1/models");
            httpRequest.Headers.Add("Authorization", $"Bearer {_apiKey}");

            var response = await HttpClient.SendAsync(httpRequest, cts.Token);
            stopwatch.Stop();

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cts.Token);
                Logger.LogError("Groq models API error: {StatusCode} - {Content}", response.StatusCode, errorContent);
                return ProviderModelListResult.CreateError(
                    $"API returned {response.StatusCode}: {errorContent}",
                    (int)stopwatch.ElapsedMilliseconds,
                    (int)response.StatusCode);
            }

            var content = await response.Content.ReadAsStringAsync(cts.Token);
            var modelsResponse = JsonSerializer.Deserialize<GroqModelsResponse>(content, JsonOptions);

            var models = modelsResponse?.Data?
                .Where(m => m.Id != null)
                .Select(m => new ProviderModelInfo
                {
                    Id = m.Id!,
                    Name = m.Id!,
                    ProviderName = Name,
                    OwnedBy = m.OwnedBy,
                    ContextLength = m.ContextWindow,
                    CreatedAt = m.Created.HasValue
                        ? DateTimeOffset.FromUnixTimeSeconds(m.Created.Value).UtcDateTime
                        : null,
                    IsAvailable = m.Active ?? true
                })
                .ToList() ?? new List<ProviderModelInfo>();

            Logger.LogInformation("Fetched {Count} models from Groq", models.Count);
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
            Logger.LogError(ex, "Failed to fetch Groq models");
            return ProviderModelListResult.CreateError(ex.Message, (int)stopwatch.ElapsedMilliseconds);
        }
    }

    // Models endpoint DTOs
    private class GroqModelsResponse
    {
        public List<GroqModelData>? Data { get; set; }
    }

    private class GroqModelData
    {
        public string? Id { get; set; }
        public string? OwnedBy { get; set; }
        public long? Created { get; set; }
        public int? ContextWindow { get; set; }
        public bool? Active { get; set; }
    }

    // Groq-specific DTOs (OpenAI-compatible)
    private class GroqRequest
    {
        public string Model { get; set; } = string.Empty;
        public List<GroqMessage> Messages { get; set; } = new();
        public double? Temperature { get; set; }
        public int? MaxTokens { get; set; }
        public double? TopP { get; set; }
        public double? FrequencyPenalty { get; set; }
        public double? PresencePenalty { get; set; }
        public List<string>? Stop { get; set; }
        public bool Stream { get; set; }
    }

    private class GroqMessage
    {
        public string Role { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
    }

    private class GroqResponse
    {
        public string? Id { get; set; }
        public string? Model { get; set; }
        public List<GroqChoice>? Choices { get; set; }
        public GroqUsage? Usage { get; set; }
    }

    private class GroqChoice
    {
        public int Index { get; set; }
        public GroqMessage? Message { get; set; }
        public string? FinishReason { get; set; }
    }

    private class GroqUsage
    {
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public int TotalTokens { get; set; }
    }
}
