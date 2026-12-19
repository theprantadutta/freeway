using System.Net;
using System.Text;
using Freeway.Domain.Entities;
using Freeway.Infrastructure.Providers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Freeway.Tests;

/// <summary>Gemini may split one reply over several parts, in either form of call.</summary>
public class GeminiReplyTests
{
    private const string Split =
        """{"candidates":[{"content":{"role":"model","parts":[{"text":"Let me think.","thought":true},{"text":"to measure the geometric truths"},{"text":" of the earth.","thoughtSignature":"abc"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":70,"totalTokenCount":82}}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_part_is_kept_and_thoughts_are_left_out(bool streamed)
    {
        var result = await Ask(streamed ? $"data: {Split}\n\n" : Split, streamed);

        Assert.True(result.Success);
        Assert.Equal("to measure the geometric truths of the earth.", result.Choices[0].Message.Content);
        Assert.Equal("stop", result.Choices[0].FinishReason);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal((12, 70, 82),
            (result.Usage.PromptTokens, result.Usage.CompletionTokens, result.Usage.TotalTokens));
    }

    [Fact]
    public async Task A_reply_cut_by_max_tokens_says_so()
    {
        var result = await Ask(
            """{"candidates":[{"content":{"parts":[{"text":"My mind"}]},"finishReason":"MAX_TOKENS"}]}""", false);

        Assert.Equal("length", result.FinishReason);
    }

    [Fact]
    public async Task A_reply_without_candidates_is_a_failure()
    {
        var result = await Ask("""{"promptFeedback":{"blockReason":"SAFETY"}}""", false);

        Assert.False(result.Success);
        Assert.Equal("No response from Gemini", result.ErrorMessage);
    }

    private static async Task<Freeway.Domain.Interfaces.ChatCompletionResult> Ask(string body, bool streamed)
    {
        var provider = new GeminiProvider(
            new HttpClient(new Stub(body, streamed)), NullLogger<GeminiProvider>.Instance);
        List<ChatMessage> messages = [new() { Role = "user", Content = "hi" }];

        if (!streamed)
        {
            return await provider.CreateChatCompletionAsync("gemini-2.5-flash", messages);
        }

        await using var stream = await provider.StreamChatCompletionAsync("gemini-2.5-flash", messages);
        await foreach (var _ in stream.ReadAllAsync())
        {
        }

        return stream.Result;
    }

    private sealed class Stub(string body, bool streamed) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, streamed ? "text/event-stream" : "application/json")
            });
    }
}
