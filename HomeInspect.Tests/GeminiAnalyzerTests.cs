using System.Net;
using System.Text;
using FluentAssertions;
using HomeInspect.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace HomeInspect.Tests;

public sealed class GeminiAnalyzerTests
{
    [Fact]
    public async Task Empty_findings_are_a_valid_analysis_result()
    {
        var handler = new StubHandler(_ => GeminiResponse("{\"findings\":[],\"summary\":\"Không phát hiện hư hỏng rõ ràng.\"}"));
        var analyzer = CreateAnalyzer(handler, "test-key");

        var result = await analyzer.AnalyzeAsync([Image()], default);

        result.Findings.Should().BeEmpty();
        result.Summary.Should().Be("Không phát hiện hư hỏng rõ ràng.");
        handler.LastRequestBody.Should().Contain("directly and clearly visible");
        handler.LastRequestBody.Should().Contain("findings array");
        handler.LastRequestBody.Should().Contain("response_schema");
    }

    [Fact]
    public async Task Missing_key_throws_without_sending_a_request()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("HTTP should not be called"));
        var analyzer = CreateAnalyzer(handler, null);

        var action = () => analyzer.AnalyzeAsync([Image()], default);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*API key*");
        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Provider_failures_throw_instead_of_returning_fabricated_findings()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var analyzer = CreateAnalyzer(handler, "invalid-key");

        var action = () => analyzer.AnalyzeAsync([Image()], default);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*all configured models*");
        handler.RequestCount.Should().Be(3);
    }

    [Fact]
    public async Task Cancellation_is_propagated()
    {
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return GeminiResponse("{\"findings\":[],\"summary\":\"\"}");
        });
        var analyzer = CreateAnalyzer(handler, "test-key");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var action = () => analyzer.AnalyzeAsync([Image()], cancellation.Token);

        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    private static GeminiAnalyzer CreateAnalyzer(StubHandler handler, string? key)
    {
        var values = new Dictionary<string, string?> { ["Gemini:ApiKey"] = key, ["Gemini:Model"] = "test-model" };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new GeminiAnalyzer(new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") }, configuration);
    }

    private static (Stream Data, string ContentType) Image() =>
        (new MemoryStream([1, 2, 3]), "image/jpeg");

    private static HttpResponseMessage GeminiResponse(string result) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(
                    new { candidates = new[] { new { content = new { parts = new[] { new { text = result } } } } } }
                ),
                Encoding.UTF8,
                "application/json"
            ),
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request))) { }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) =>
            this.response = response;

        public int RequestCount { get; private set; }
        public string LastRequestBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastRequestBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return await response(request, cancellationToken);
        }
    }
}
