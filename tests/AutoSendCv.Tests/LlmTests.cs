using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSendCv.Domain;
using AutoSendCv.Infra.DeepSeek;
using AutoSendCv.Infra.Gemini;
using AutoSendCv.Infra.MultiLlm;
using AutoSendCv.Infra.Ollama;

namespace AutoSendCv.Tests;

/// <summary>Servidor HTTP local que responde cada chamada com o próximo item e guarda os pedidos.</summary>
public sealed class FakeApi : IDisposable
{
    private readonly HttpListener _listener = new();
    public string Url { get; }
    public List<(string Path, string? Key, JsonNode Body)> Requests { get; } = [];

    public FakeApi(params (int Status, string Body)[] replies)
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = Task.Run(async () =>
        {
            foreach (var (status, body) in replies)
            {
                var context = await _listener.GetContextAsync();
                Requests.Add((context.Request.Url!.AbsolutePath, context.Request.Headers["x-goog-api-key"] ?? context.Request.Headers["Authorization"],
                    (await JsonNode.ParseAsync(context.Request.InputStream))!));
                context.Response.StatusCode = status;
                await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body));
                context.Response.Close();
            }
        });
    }

    public static (int, string) Gemini(string text) => (200, JsonSerializer.Serialize(new { candidates = new[] { new { content = new { parts = new[] { new { text } } } } } }));
    public static (int, string) DeepSeek(string content) => (200, JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } }));
    public void Dispose() => _listener.Close();
}

[Collection("MatchPrompt")]
public class LlmTests
{
    private const string OneMatch = """{"matches":[{"index":0,"role":null,"reason":"ok","contact_type":"email","contact_target":"rh@empresa.com"}]}""";

    [Fact]
    public async Task Gemini_requires_key() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => new GeminiClient("", "").MatchResumeAsync("b64", "application/pdf", ["vaga"], default));

    [Fact]
    public async Task Gemini_match_sends_resume_inline_and_parses_result()
    {
        using var api = new FakeApi(FakeApi.Gemini(OneMatch));
        var result = await new GeminiClient("test-key", "m", api.Url).MatchResumeAsync("data:application/pdf;base64,aGVs bG8=", "application/pdf", ["Vaga Go"], default);

        var match = Assert.Single(result.Matches);
        Assert.Equal((0, "", "email", "rh@empresa.com"), (match.Index, match.Role, match.ContactType, match.ContactTarget));
        var (path, key, body) = Assert.Single(api.Requests);
        Assert.Equal(("/models/m:generateContent", "test-key"), (path, key));
        Assert.Equal("aGVsbG8=", (string?)body["contents"]![0]!["parts"]![0]!["inlineData"]!["data"]);
        Assert.Contains("0: Vaga Go", (string?)body["contents"]![0]!["parts"]![1]!["text"]);
        Assert.Equal("OBJECT", (string?)body["generationConfig"]!["responseSchema"]!["type"]);
    }

    [Fact]
    public async Task Gemini_extracts_image_by_ocr_and_scanned_pdf_whole()
    {
        using var api = new FakeApi(FakeApi.Gemini("VAGA rh@empresa.com"), FakeApi.Gemini("Fulano de Tal"), FakeApi.Gemini("  "));
        var client = new GeminiClient("k", "m", api.Url);
        Assert.Equal("VAGA rh@empresa.com", await client.ExtractTextAsync("aGVsbG8=", "image/jpeg", default));
        Assert.Equal("Fulano de Tal", await client.ExtractTextAsync(TestData.ImageOnlyPdfB64(), "application/pdf", default));
        Assert.Equal("application/pdf", (string?)api.Requests[1].Body["contents"]![0]!["parts"]![0]!["inlineData"]!["mimeType"]);
        // OCR vazio é erro, para o fallback tentar o outro provedor.
        await Assert.ThrowsAnyAsync<Exception>(() => client.ExtractTextAsync(TestData.ImageOnlyPdfB64(), "application/pdf", default));
    }

    [Fact]
    public async Task Garbage_pdf_fails_without_calling_the_api()
    {
        using var api = new FakeApi();
        await Assert.ThrowsAnyAsync<Exception>(() => new GeminiClient("k", "m", api.Url).ExtractTextAsync("bm90IGEgcGRm", "application/pdf", default));
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Error_status_carries_the_provider_and_code()
    {
        using var api = new FakeApi((429, "quota"));
        var e = await Assert.ThrowsAsync<LlmStatusException>(() => new GeminiClient("k", "m", api.Url).ExtractTextAsync("aGVsbG8=", "image/png", default));
        Assert.Equal(("gemini", 429), (e.Provider, e.Code));
    }

    [Fact]
    public async Task DeepSeek_sends_images_as_data_url()
    {
        using var api = new FakeApi(FakeApi.DeepSeek("VAGA"), FakeApi.DeepSeek("Fulano de Tal"));
        var client = new DeepSeekClient("k", "m", api.Url);
        Assert.Equal("VAGA", await client.ExtractTextAsync("aGVsbG8=", "image/jpeg", default));
        Assert.Equal("Fulano de Tal", await client.ExtractTextAsync(TestData.ImageOnlyPdfB64(), "application/pdf", default));

        string? ImageUrl(int i) => (string?)api.Requests[i].Body["messages"]![0]!["content"]![1]!["image_url"]!["url"];
        Assert.Equal("data:image/jpeg;base64,aGVsbG8=", ImageUrl(0));
        Assert.StartsWith("data:image/png;base64,iVBOR", ImageUrl(1));
        Assert.Equal("Bearer k", api.Requests[0].Key);
    }

    // Currículo sem texto ia vazio no prompt e a resposta era sempre zero matches, sem erro nenhum.
    [Fact]
    public async Task DeepSeek_blank_resume_is_an_error()
    {
        using var api = new FakeApi(FakeApi.DeepSeek(""));
        await Assert.ThrowsAnyAsync<Exception>(() => new DeepSeekClient("k", "m", api.Url).MatchResumeAsync(TestData.ImageOnlyPdfB64(), "application/pdf", ["vaga"], default));
        Assert.Single(api.Requests);
    }

    [Fact]
    public async Task DeepSeek_match_embeds_resume_text()
    {
        using var api = new FakeApi(FakeApi.DeepSeek(OneMatch));
        var result = await new DeepSeekClient("k", "m", api.Url).MatchResumeAsync(Convert.ToBase64String("Meu CV"u8), "text/plain", ["Vaga"], default);
        Assert.Single(result.Matches);
        Assert.Contains("Meu CV", (string?)api.Requests[0].Body["messages"]![1]!["content"]);
        Assert.Equal("json_object", (string?)api.Requests[0].Body["response_format"]!["type"]);
    }

    [Fact]
    public async Task Ollama_embeds_in_order()
    {
        using var api = new FakeApi((200, """{"embeddings":[[1,0.5],[0,1]]}"""));
        var client = new OllamaClient(api.Url, "nomic");
        Assert.Equal([[1, 0.5f], [0, 1]], await client.GetEmbeddingsAsync(["a", "b"], default));
        Assert.Equal("/api/embed", api.Requests[0].Path);
        Assert.Empty(await client.GetEmbeddingsAsync([], default));
    }
}

public class FallbackTests
{
    private class Flaky(params Exception[] errors) : ILlmService
    {
        public int Calls { get; private set; }
        public Task<MatchResult> MatchResumeAsync(string f, string m, IReadOnlyList<string> v, CancellationToken ct) => throw new NotImplementedException();
        public Task<List<float[]>> GetEmbeddingsAsync(IReadOnlyList<string> t, CancellationToken ct) => throw new NotImplementedException();
        public Task<string> ExtractTextAsync(string f, string m, CancellationToken ct) =>
            Calls++ < errors.Length ? Task.FromException<string>(errors[Calls - 1]) : Task.FromResult("ok");
    }

    private static LlmStatusException Status(string provider, int code) => new(provider, code, "");

    private static async Task RunAsync(Flaky primary, Flaky secondary, int primaryCalls, int secondaryCalls, CancellationToken ct = default)
    {
        try
        {
            await new FallbackLlmService(primary, secondary) { Backoff = _ => TimeSpan.Zero }.ExtractTextAsync("", "", ct);
        }
        finally
        {
            Assert.Equal((primaryCalls, secondaryCalls), (primary.Calls, secondary.Calls));
        }
    }

    [Fact]
    public Task Retry_succeeds_on_second_attempt() => RunAsync(new(Status("gemini", 503)), new(), 2, 0);

    [Fact]
    public Task Exhausted_primary_falls_back() => RunAsync(new(Status("gemini", 503), Status("gemini", 503), Status("gemini", 503)), new(), 3, 1);

    [Theory]
    [InlineData(429)]
    [InlineData(401)]
    public Task Gemini_quota_and_auth_errors_do_not_retry(int code) => RunAsync(new(Status("gemini", code)), new(), 1, 1);

    [Fact]
    public Task DeepSeek_429_retries() => RunAsync(new(Status("gemini", 401)), new(Status("deepseek", 429)), 1, 2);

    // Timeout do HttpClient chega como TaskCanceledException, mas não é cancelamento do chamador.
    [Fact]
    public Task Http_timeout_retries() => RunAsync(new(new TaskCanceledException()), new(), 2, 0);

    [Fact]
    public async Task Both_failing_returns_the_secondary_error()
    {
        var want = Status("deepseek", 500);
        var net = new HttpRequestException("net");
        Assert.Same(want, await Assert.ThrowsAsync<LlmStatusException>(() => RunAsync(new(net, net, net), new(want, want, want), 3, 3)));
    }

    [Fact]
    public Task Cancelled_token_stops() =>
        Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(new(new OperationCanceledException()), new(), 1, 0, new CancellationToken(true)));
}
