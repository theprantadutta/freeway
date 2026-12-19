using System.Net;
using System.Text;
using System.Text.Json;
using Freeway.Application.Features.Models.Commands;
using Freeway.Domain.Entities;
using Freeway.Domain.Interfaces;
using Freeway.Infrastructure.Providers;
using Freeway.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Freeway.Tests;

/// <summary>
/// The free lane may only use models that answer a chat with text, and providers that
/// cannot produce a bill.
/// </summary>
public class FreeLaneTests
{
    private const string Music = "google/lyria-4";

    [Fact]
    public async Task A_music_model_is_not_selected_even_with_the_largest_context()
    {
        var cache = await Loaded(
            Model(Music, "text+audio->text+audio", 1_048_576),
            Model("z-ai/glm:free", "text->text", 200_000));

        Assert.Equal("z-ai/glm:free", cache.GetSelectedFreeModel()?.Id);
    }

    [Theory]
    [InlineData("text->text", true)]
    [InlineData("text+image+audio->text", true)]
    [InlineData(null, true)] // the catalog does not say
    [InlineData("text+image->text+audio", false)]
    [InlineData("text->image", false)]
    public async Task Only_text_output_counts_as_chat(string? modality, bool selected)
    {
        var cache = await Loaded(Model("a/model:free", modality, 1000));

        Assert.Equal(selected, cache.GetSelectedFreeModel() is not null);
    }

    [Fact]
    public async Task A_selected_model_that_stops_being_text_only_is_replaced_on_refresh()
    {
        var source = new FakeOpenRouter
        {
            Models = [Model("a/one:free", "text->text", 2000), Model("a/two:free", "text->text", 1000)]
        };
        var cache = new ModelCacheService(source, NullLogger<ModelCacheService>.Instance);
        await cache.RefreshModelsAsync();
        Assert.Equal("a/one:free", cache.GetSelectedFreeModel()?.Id);

        source.Models = [Model("a/one:free", "text->text+audio", 2000), Model("a/two:free", "text->text", 1000)];
        await cache.RefreshModelsAsync();

        Assert.Equal("a/two:free", cache.GetSelectedFreeModel()?.Id);
    }

    [Fact]
    public async Task A_music_model_cannot_be_selected_by_hand()
    {
        var cache = await Loaded(Model(Music, "text->text+audio", 9000), Model("a/chat:free", "text->text", 1000));

        var result = await new SetSelectedFreeModelCommandHandler(cache)
            .Handle(new SetSelectedFreeModelCommand(Music), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(400, result.StatusCode);
        Assert.Equal("a/chat:free", cache.GetSelectedFreeModel()?.Id);
    }

    [Fact]
    public async Task The_text_only_rule_leaves_paid_models_alone()
    {
        var paid = Model("a/paid-audio", "text->text+audio", 100_000);
        paid.Pricing = new OpenRouterPricing { Prompt = "0.0000001", Completion = "0.0000002" };

        var cache = await Loaded(paid);

        Assert.True(Assert.Single(cache.GetPaidModels()).IsGeneralChat);
    }

    [Fact]
    public async Task The_free_lane_never_calls_a_music_model_or_huggingface()
    {
        var cache = await Loaded(Model(Music, "text->text+audio", 9000), Model("a/chat:free", "text->text", 1000));
        var handler = new RecordingHandler(HttpStatusCode.OK);
        var huggingFace = HuggingFace(handler);
        var openRouter = new FakeProvider();
        var models = new ProviderModelCache(NullLogger<ProviderModelCache>.Instance);
        models.UpdateModels("huggingface", (await huggingFace.FetchModelsAsync()).Models);

        var result = await new ProviderOrchestrator(
                [huggingFace, openRouter],
                new ProviderBenchmarkCache(null!, NullLogger<ProviderBenchmarkCache>.Instance),
                models,
                cache,
                new ModelCooldownCache(NullLogger<ModelCooldownCache>.Instance),
                NullLogger<ProviderOrchestrator>.Instance)
            .ExecuteWithFallbackAsync([new ChatMessage { Role = "user", Content = "hi" }]);

        Assert.False(result.Success);
        Assert.Equal(["a/chat:free"], openRouter.Called.Distinct());
        Assert.Null(handler.Url);
    }

    [Fact]
    public async Task HuggingFace_posts_to_the_router_with_the_model_in_the_body()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);

        var result = await HuggingFace(handler).CreateChatCompletionAsync(
            "meta-llama/Llama-3.1-8B-Instruct", [new ChatMessage { Role = "user", Content = "hi" }]);

        Assert.True(result.Success);
        Assert.Equal("hello", result.Choices[0].Message.Content);
        AssertRouterRequest(handler);
    }

    [Fact]
    public async Task HuggingFace_streams_from_the_router_too()
    {
        var handler = new RecordingHandler(HttpStatusCode.PaymentRequired);

        await using var stream = await HuggingFace(handler).StreamChatCompletionAsync(
            "meta-llama/Llama-3.1-8B-Instruct", [new ChatMessage { Role = "user", Content = "hi" }]);

        Assert.False(stream.Opened);
        Assert.Equal(402, stream.Result.HttpStatusCode);
        AssertRouterRequest(handler);
    }

    [Fact]
    public async Task Tool_callers_and_second_names_are_not_picked()
    {
        var toolCaller = Model("scaledown/toolcall:free", "text->text", 1_000_000);
        toolCaller.SupportedParameters = ["tools", "tool_choice"];

        var cache = await Loaded(
            toolCaller, Model("~z-ai/glm-latest:free", "text->text", 900_000), Model("a/chat:free", "text->text", 1000));

        Assert.Equal("a/chat:free", cache.GetSelectedFreeModel()?.Id);
        Assert.Single(cache.GetFreeModels(), m => m.IsGeneralChat);
    }

    [Fact]
    public async Task A_free_model_that_is_withdrawn_is_replaced_on_refresh()
    {
        var source = new FakeOpenRouter
        {
            Models = [Model("a/leaving:free", "text->text", 2000), Model("a/staying:free", "text->text", 1000)]
        };
        var cache = new ModelCacheService(source, NullLogger<ModelCacheService>.Instance);
        await cache.RefreshModelsAsync();
        Assert.Equal("a/leaving:free", cache.GetSelectedFreeModel()?.Id);

        source.Models = [Model("a/staying:free", "text->text", 1000)];
        await cache.RefreshModelsAsync();

        Assert.Equal("a/staying:free", cache.GetSelectedFreeModel()?.Id);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(10, true)]
    public async Task A_free_model_on_its_last_day_is_not_picked(int daysLeft, bool picked)
    {
        var model = Model("a/chat:free", "text->text", 1000);
        model.ExpirationDate = DateTime.UtcNow.AddDays(daysLeft).ToString("yyyy-MM-dd");

        Assert.Equal(picked, (await Loaded(model)).GetSelectedFreeModel() is not null);
    }

    [Fact]
    public async Task A_model_withdrawn_between_refreshes_costs_one_failed_try_not_the_chat()
    {
        var openRouter = new FakeProvider
        {
            Answer = id => id == "a/gone:free"
                ? new ChatCompletionResult { Success = false, HttpStatusCode = 404 }
                : new ChatCompletionResult
                {
                    Choices = [new ChatCompletionChoice { Message = new ChatMessage { Role = "assistant", Content = "hello" } }]
                }
        };
        var orchestrator = new ProviderOrchestrator(
            [openRouter],
            new ProviderBenchmarkCache(null!, NullLogger<ProviderBenchmarkCache>.Instance),
            new ProviderModelCache(NullLogger<ProviderModelCache>.Instance),
            await Loaded(Model("a/gone:free", "text->text", 2000), Model("a/chat:free", "text->text", 1000)),
            new ModelCooldownCache(NullLogger<ModelCooldownCache>.Instance),
            NullLogger<ProviderOrchestrator>.Instance);
        List<ChatMessage> hi = [new() { Role = "user", Content = "hi" }];

        Assert.True((await orchestrator.ExecuteWithFallbackAsync(hi)).Success);
        Assert.True((await orchestrator.ExecuteWithFallbackAsync(hi)).Success);
        Assert.Equal(["a/gone:free", "a/chat:free", "a/chat:free"], openRouter.Called);
    }

    [Theory]
    [InlineData(false, null, false, null)]
    [InlineData(true, "max,high,low", null, "low")]
    [InlineData(true, null, null, "low")]
    [InlineData(true, "high,medium", null, "medium")]
    public async Task A_free_model_thinks_as_little_as_it_allows(
        bool mandatory, string? efforts, bool? enabled, string? effort)
    {
        var model = Model("a/chat:free", "text->text", 1000);
        model.Reasoning = new OpenRouterReasoning { Mandatory = mandatory, SupportedEfforts = efforts?.Split(',').ToList() };

        var least = (await Loaded(model)).GetSelectedFreeModel()!.LeastReasoning;

        Assert.Equal(enabled, least?.Enabled);
        Assert.Equal(effort, least?.Effort);
    }

    [Fact]
    public async Task An_empty_reply_moves_on_to_the_next_model_and_rests_the_first()
    {
        var thinker = Model("a/thinker:free", "text->text", 2000);
        thinker.Reasoning = new OpenRouterReasoning();
        var openRouter = new FakeProvider
        {
            Answer = id => new ChatCompletionResult
            {
                Choices =
                [
                    new ChatCompletionChoice
                    {
                        Message = new ChatMessage { Role = "assistant", Content = id == "a/thinker:free" ? "" : "hello" },
                        FinishReason = id == "a/thinker:free" ? "length" : "stop"
                    }
                ]
            }
        };
        var orchestrator = new ProviderOrchestrator(
            [openRouter],
            new ProviderBenchmarkCache(null!, NullLogger<ProviderBenchmarkCache>.Instance),
            new ProviderModelCache(NullLogger<ProviderModelCache>.Instance),
            await Loaded(thinker, Model("a/chat:free", "text->text", 1000)),
            new ModelCooldownCache(NullLogger<ModelCooldownCache>.Instance),
            NullLogger<ProviderOrchestrator>.Instance);
        List<ChatMessage> hi = [new() { Role = "user", Content = "hi" }];
        var options = new ChatCompletionOptions { MaxTokens = 1400 };

        var first = await orchestrator.ExecuteWithFallbackAsync(hi, options);
        var second = await orchestrator.ExecuteWithFallbackAsync(hi, options);

        Assert.Equal("hello", first.Choices[0].Message.Content);
        Assert.True(second.Success);
        Assert.Equal(["a/thinker:free", "a/chat:free", "a/chat:free"], openRouter.Called);
        Assert.False(openRouter.Options[0]!.Reasoning!.Enabled);
        Assert.Equal(1400, openRouter.Options[0]!.MaxTokens);
        Assert.Null(options.Reasoning); // the caller's own options are not touched
    }

    [Fact]
    public async Task OpenRouter_is_sent_the_reasoning_setting()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);

        await new OpenRouterProvider(new HttpClient(handler), NullLogger<OpenRouterProvider>.Instance, await Loaded())
            .CreateChatCompletionAsync("a/chat:free", [new ChatMessage { Role = "user", Content = "hi" }],
                new ChatCompletionOptions { Reasoning = new ReasoningOptions { Enabled = false } });

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.False(body.RootElement.GetProperty("reasoning").GetProperty("enabled").GetBoolean());
    }

    private static void AssertRouterRequest(RecordingHandler handler)
    {
        Assert.Equal("https://router.huggingface.co/v1/chat/completions", handler.Url);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("meta-llama/Llama-3.1-8B-Instruct", body.RootElement.GetProperty("model").GetString());
    }

    private static HuggingFaceProvider HuggingFace(HttpMessageHandler handler)
    {
        // The provider reads its key once, when built.
        var previous = Environment.GetEnvironmentVariable("HUGGINGFACE_API_KEY");
        Environment.SetEnvironmentVariable("HUGGINGFACE_API_KEY", "test");
        try
        {
            return new HuggingFaceProvider(new HttpClient(handler), NullLogger<HuggingFaceProvider>.Instance);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HUGGINGFACE_API_KEY", previous);
        }
    }

    private static async Task<ModelCacheService> Loaded(params OpenRouterModel[] models)
    {
        var cache = new ModelCacheService(
            new FakeOpenRouter { Models = [.. models] }, NullLogger<ModelCacheService>.Instance);
        await cache.RefreshModelsAsync();
        return cache;
    }

    private static OpenRouterModel Model(string id, string? modality, int context) => new()
    {
        Id = id,
        Name = id,
        ContextLength = context,
        Pricing = new OpenRouterPricing { Prompt = "0", Completion = "0" },
        Architecture = new OpenRouterArchitecture { Modality = modality },
        SupportedParameters = ["temperature"]
    };

    private sealed class RecordingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri!.ToString();
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(
                    """{"id":"1","choices":[{"index":0,"message":{"role":"assistant","content":"hello"}}]}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>Stands in for OpenRouter and turns every model down, so the whole walk is seen.</summary>
    private sealed class FakeProvider : IAiProvider
    {
        public List<string> Called { get; } = [];
        public List<ChatCompletionOptions?> Options { get; } = [];
        public Func<string, ChatCompletionResult>? Answer { get; init; }
        public string Name => "openrouter";
        public string DisplayName => Name;
        public bool IsEnabled => true;
        public bool IsFreeProvider => false;
        public string DefaultModelId => "";

        public Task<ChatCompletionResult> CreateChatCompletionAsync(
            string modelId, List<ChatMessage> messages, ChatCompletionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Called.Add(modelId);
            Options.Add(options);
            return Task.FromResult(Answer?.Invoke(modelId) ?? new ChatCompletionResult { Success = false, HttpStatusCode = 429 });
        }

        public Task<ChatCompletionStream> StreamChatCompletionAsync(
            string modelId, List<ChatMessage> messages, ChatCompletionOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeOpenRouter : IOpenRouterService
    {
        public List<OpenRouterModel> Models { get; set; } = [];

        public Task<List<OpenRouterModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Models);

        public Task<List<OpenRouterModel>> GetImageModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new List<OpenRouterModel>());

        public Task<OpenRouterCredit?> GetCreditsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ChatCompletionResult> CreateChatCompletionAsync(
            string modelId, List<ChatMessage> messages, ChatCompletionOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ChatCompletionStream> StreamChatCompletionAsync(
            string modelId, List<ChatMessage> messages, ChatCompletionOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
