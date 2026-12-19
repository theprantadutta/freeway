using System.Net;
using System.Text;
using Freeway.Domain.Entities;
using Freeway.Domain.Interfaces;
using Freeway.Infrastructure.Jobs;
using Freeway.Infrastructure.Providers;
using Freeway.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Freeway.Tests;

/// <summary>Used-up quotas are waited out rather than asked again, and shared out fairly.</summary>
public class FreeLaneQuotaTests
{
    private static readonly List<ChatMessage> Hello = [new() { Role = "user", Content = "hi" }];

    // Bodies as the live providers sent them, shortened.
    private const string GroqDaily =
        """{"error":{"message":"Rate limit reached for model `qwen/qwen3.8-27b` on requests per day (RPD): Limit 100, Used 100, Requested 1. Please try again in 14m24s. Need more tokens?","code":"rate_limit_exceeded"}}""";
    private const string GroqTooLarge =
        """{"error":{"message":"Request too large for model `qwen/qwen3.8-27b` on output tokens per minute (OTPM): Limit 1000, Requested 1400."}}""";
    private const string GeminiDaily =
        """{"error":{"code":429,"message":"You exceeded your current quota.\nPlease retry in 7h59m33.5s."}}""";
    private const string NoRetryTime = """{"object":"error","message":"Rate limit exceeded","code":"1300"}""";

    [Theory]
    [InlineData(GroqDaily, 864.0)]
    [InlineData(GroqTooLarge, 0.0)]
    [InlineData(GeminiDaily, 28773.5)]
    [InlineData("""{"message":"try again in 250ms"}""", 0.25)]
    [InlineData(NoRetryTime, null)]
    public async Task The_retry_time_is_read_from_the_error(string body, double? seconds)
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.TooManyRequests, body));

        var result = await Groq(handler).CreateChatCompletionAsync("m", Hello);
        await using var stream = await Groq(handler).StreamChatCompletionAsync("m", Hello);

        Assert.NotNull(result.RateLimit);
        Assert.Equal(seconds, result.RateLimit.RetryAfter?.TotalSeconds);
        Assert.Equal(result.RateLimit, stream.Result.RateLimit);
        Assert.False(result.RateLimit.AccountWide);
    }

    [Fact]
    public async Task The_retry_after_header_is_used_when_the_body_says_nothing()
    {
        var result = await Groq(new StubHandler(_ =>
        {
            var response = Json(HttpStatusCode.TooManyRequests, NoRetryTime);
            response.Headers.TryAddWithoutValidation("Retry-After", "90");
            return response;
        })).CreateChatCompletionAsync("m", Hello);

        Assert.Equal(TimeSpan.FromSeconds(90), result.RateLimit?.RetryAfter);
    }

    [Fact]
    public async Task OpenRouters_daily_allowance_covers_the_whole_account()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeMilliseconds();
        var body = """{"error":{"message":"Rate limit exceeded: free-models-per-day-high-balance. ","code":429,"metadata":{"headers":{"X-RateLimit-Limit":"1000","X-RateLimit-Reset":"RESET"}}}}"""
            .Replace("RESET", reset.ToString());

        var result = await Groq(new StubHandler(_ => Json(HttpStatusCode.TooManyRequests, body)))
            .CreateChatCompletionAsync("m", Hello);

        Assert.True(result.RateLimit!.AccountWide);
        Assert.InRange(result.RateLimit.RetryAfter!.Value.TotalHours, 4.9, 5.0);
    }

    [Fact]
    public async Task A_used_up_provider_is_skipped_until_its_limit_resets()
    {
        var clock = new Clock();
        var calls = 0;
        var run = Orchestrator(clock, new StubHandler(_ =>
        {
            calls++;
            return calls == 1 ? Json(HttpStatusCode.TooManyRequests, GroqDaily) : Answer();
        }));

        Assert.False((await run()).Success);
        Assert.False((await run()).Success);
        Assert.Equal(1, calls);

        clock.Now += TimeSpan.FromMinutes(15);
        Assert.True((await run()).Success);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_request_that_was_only_too_large_does_not_park_the_provider()
    {
        var calls = 0;
        var run = Orchestrator(new Clock(), new StubHandler(_ =>
            ++calls == 1 ? Json(HttpStatusCode.TooManyRequests, GroqTooLarge) : Answer()));

        Assert.False((await run()).Success);
        Assert.True((await run()).Success);
    }

    [Fact]
    public void Without_a_retry_time_the_wait_doubles_up_to_an_hour()
    {
        var clock = new Clock();
        var cache = Cooldown(clock);

        foreach (var minutes in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            cache.MarkRateLimited("x", null);
            cache.MarkRateLimited("x", null); // in flight at the same time: no second step
            clock.Now += TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1);
            Assert.True(cache.IsRateLimited("x"));
            clock.Now += TimeSpan.FromSeconds(1);
            Assert.False(cache.IsRateLimited("x"));
        }

        cache.Clear("x");
        cache.MarkRateLimited("x", null);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.False(cache.IsRateLimited("x"));
    }

    [Fact]
    public async Task The_health_check_tests_the_model_in_use_and_a_quota_is_not_poor_health()
    {
        var bodies = new List<string>();
        var groq = Groq(new StubHandler(request =>
        {
            bodies.Add(request.Content!.ReadAsStringAsync().Result);
            return Json(HttpStatusCode.TooManyRequests, GroqDaily);
        }));
        var scores = new ProviderBenchmarkCache(null!, NullLogger<ProviderBenchmarkCache>.Instance);
        var job = new ProviderBenchmarkJob(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            [groq], scores, Models(), Cooldown(new Clock()), NullLogger<ProviderBenchmarkJob>.Instance);

        await job.RunBenchmarkAsync();
        await job.RunBenchmarkAsync();

        Assert.Contains("qwen/live-model", Assert.Single(bodies)); // the second run is parked
        Assert.Null(scores.GetProviderScore("groq"));
    }

    [Theory]
    [InlineData(null, null, 300)]
    [InlineData("50", null, 50)]
    [InlineData("0", null, null)]
    [InlineData("nonsense", null, 300)]
    [InlineData("50", "ai persona:800", 800)]
    [InlineData("0", "AI Persona:0", 0)]
    [InlineData("50", "atlas:5", 50)]
    public void Each_project_gets_its_own_limit_or_the_default(string? all, string? own, int? expected) =>
        Assert.Equal(expected, FreeLaneQuota.LimitFor(all, own, Guid.NewGuid(), "AI Persona"));

    private static Func<Task<ChatCompletionResult>> Orchestrator(Clock clock, HttpMessageHandler handler)
    {
        var orchestrator = new ProviderOrchestrator(
            [Groq(handler)],
            new ProviderBenchmarkCache(null!, NullLogger<ProviderBenchmarkCache>.Instance),
            Models(),
            new ModelCacheService(null!, NullLogger<ModelCacheService>.Instance),
            Cooldown(clock),
            NullLogger<ProviderOrchestrator>.Instance);
        return () => orchestrator.ExecuteWithFallbackAsync(Hello);
    }

    private static ProviderModelCache Models()
    {
        var models = new ProviderModelCache(NullLogger<ProviderModelCache>.Instance);
        models.UpdateModels("groq",
            [new ProviderModelInfo { Id = "qwen/live-model", Name = "Live", ProviderName = "groq", IsAvailable = true }]);
        return models;
    }

    private static ModelCooldownCache Cooldown(Clock clock) => new(NullLogger<ModelCooldownCache>.Instance, clock);

    private static GroqProvider Groq(HttpMessageHandler handler)
    {
        var previous = Environment.GetEnvironmentVariable("GROQ_API_KEY");
        Environment.SetEnvironmentVariable("GROQ_API_KEY", "test");
        try
        {
            return new GroqProvider(new HttpClient(handler), NullLogger<GroqProvider>.Instance);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GROQ_API_KEY", previous);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Answer() => Json(HttpStatusCode.OK,
        """{"id":"1","choices":[{"index":0,"message":{"role":"assistant","content":"hello"}}]}""");

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
