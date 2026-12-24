using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSendCv.Domain;
using AutoSendCv.Infra.MultiLlm;
using AutoSendCv.Infra.Ollama;
using AutoSendCv.Infra.OpenAi;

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
                Requests.Add((context.Request.Url!.AbsolutePath, context.Request.Headers["Authorization"],
                    (await JsonNode.ParseAsync(context.Request.InputStream))!));
                context.Response.StatusCode = status;
                await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body));
                context.Response.Close();
            }
        });
    }

    public static (int, string) Chat(string content) => (200, JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } }));
    public void Dispose() => _listener.Close();
}

[Collection("MatchPrompt")]
public class LlmTests
{
    private const string OneMatch = """{"matches":[{"index":0,"role":null,"reason":"ok","contact_type":"email","contact_target":"rh@empresa.com"}]}""";

    private static OpenAiClient Client(FakeApi api) => new(new(api.Url, "m", "k"));

    [Fact]
    public async Task Missing_configuration_is_an_error() =>
        Assert.Contains("OPENAI_API_HOST", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new OpenAiClient(new("", "")).ExtractTextAsync("aGVsbG8=", "image/png", default))).Message);

    [Theory]
    [InlineData(OneMatch)]
    [InlineData("Aqui está:\n```json\n" + OneMatch + "\n```")]
    public async Task Match_embeds_the_resume_and_parses_the_result(string reply)
    {
        using var api = new FakeApi(FakeApi.Chat(reply));
        var result = await Client(api).MatchResumeAsync(Convert.ToBase64String("Meu CV"u8), "text/plain", ["Vaga Go"], default);

        var match = Assert.Single(result.Matches);
        Assert.Equal((0, "", "email", "rh@empresa.com"), (match.Index, match.Role, match.ContactType, match.ContactTarget));
        var (path, key, body) = Assert.Single(api.Requests);
        Assert.Equal(("/chat/completions", "Bearer k", "m"), (path, key, (string?)body["model"]));
        Assert.Contains("Meu CV", (string?)body["messages"]![1]!["content"]);
        Assert.Contains("0: Vaga Go", (string?)body["messages"]![1]!["content"]);
        Assert.Equal("json_object", (string?)body["response_format"]!["type"]);
        Assert.Null(body["temperature"]);
    }

    [Fact]
    public async Task Answer_without_json_is_an_error()
    {
        using var api = new FakeApi(FakeApi.Chat("não sei"));
        await Assert.ThrowsAsync<JsonException>(() => Client(api).MatchResumeAsync(Convert.ToBase64String("CV"u8), "text/plain", ["Vaga"], default));
    }

    [Fact]
    public async Task Optional_settings_reach_the_request()
    {
        using var api = new FakeApi(FakeApi.Chat("VAGA"), FakeApi.Chat(OneMatch));
        var client = new OpenAiClient(new(api.Url + "/", "texto", VisionModel: "visao", Temperature: 0.2));
        await client.ExtractTextAsync("aGVsbG8=", "image/png", default);
        await client.MatchResumeAsync(Convert.ToBase64String("CV"u8), "text/plain", ["Vaga"], default);
        Assert.Equal(["visao", "texto"], api.Requests.Select(r => (string?)r.Body["model"]));
        Assert.Equal(0.2, (double?)api.Requests[0].Body["temperature"]);
        Assert.Equal(("/chat/completions", null), (api.Requests[0].Path, api.Requests[0].Key)); // sem chave, sem cabeçalho
    }

    [Fact]
    public async Task Images_go_as_data_url()
    {
        using var api = new FakeApi(FakeApi.Chat("VAGA"), FakeApi.Chat("Fulano de Tal"));
        Assert.Equal("VAGA", await Client(api).ExtractTextAsync("aGVsbG8=", "image/jpeg", default));
        Assert.Equal("Fulano de Tal", await Client(api).ExtractTextAsync(TestData.ImageOnlyPdfB64(), "application/pdf", default));

        string? ImageUrl(int i) => (string?)api.Requests[i].Body["messages"]![0]!["content"]![1]!["image_url"]!["url"];
        Assert.Equal("data:image/jpeg;base64,aGVsbG8=", ImageUrl(0));
        Assert.StartsWith("data:image/png;base64,iVBOR", ImageUrl(1));
    }

    // Currículo sem texto ia vazio no prompt e a resposta era sempre zero matches, sem erro nenhum.
    [Fact]
    public async Task Blank_resume_is_an_error()
    {
        using var api = new FakeApi(FakeApi.Chat(" "));
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(api).MatchResumeAsync(TestData.ImageOnlyPdfB64(), "application/pdf", ["vaga"], default));
        Assert.Single(api.Requests);
    }

    [Fact]
    public async Task Garbage_pdf_fails_without_calling_the_api()
    {
        using var api = new FakeApi();
        await Assert.ThrowsAnyAsync<Exception>(() => Client(api).ExtractTextAsync("bm90IGEgcGRm", "application/pdf", default));
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Error_status_carries_the_code()
    {
        using var api = new FakeApi((429, "quota"));
        Assert.Equal(429, (await Assert.ThrowsAsync<LlmStatusException>(() => Client(api).ExtractTextAsync("aGVsbG8=", "image/png", default))).Code);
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

    private static LlmStatusException Status(int code) => new("host", code, "");

    private static async Task RunAsync(Flaky primary, Flaky? secondary, int primaryCalls, int secondaryCalls, CancellationToken ct = default)
    {
        try
        {
            await new FallbackLlmService(primary, secondary) { Backoff = _ => TimeSpan.Zero }.ExtractTextAsync("", "", ct);
        }
        finally
        {
            Assert.Equal((primaryCalls, secondaryCalls), (primary.Calls, secondary?.Calls ?? 0));
        }
    }

    [Fact]
    public Task Retry_succeeds_on_second_attempt() => RunAsync(new(Status(503)), new(), 2, 0);

    [Fact]
    public Task Exhausted_primary_falls_back() => RunAsync(new(Status(503), Status(503), Status(503)), new(), 3, 1);

    [Theory]
    [InlineData(429)]
    [InlineData(401)]
    public Task Primary_quota_and_auth_errors_go_straight_to_the_fallback(int code) => RunAsync(new(Status(code)), new(), 1, 1);

    [Fact]
    public Task Last_provider_429_retries() => RunAsync(new(Status(401)), new(Status(429)), 1, 2);

    [Fact]
    public Task Without_fallback_429_retries() => RunAsync(new(Status(429)), null, 2, 0);

    [Fact]
    public Task Without_fallback_the_primary_error_surfaces() =>
        Assert.ThrowsAsync<LlmStatusException>(() => RunAsync(new(Status(401)), null, 1, 0));

    // Timeout do HttpClient chega como TaskCanceledException, mas não é cancelamento do chamador.
    [Fact]
    public async Task Http_timeout_goes_to_the_fallback_or_retries_without_one()
    {
        await RunAsync(new(new TaskCanceledException()), new(), 1, 1);
        await RunAsync(new(new TaskCanceledException()), null, 2, 0);
    }

    [Fact]
    public async Task Both_failing_returns_the_secondary_error()
    {
        var want = Status(500);
        var net = new HttpRequestException("net");
        Assert.Same(want, await Assert.ThrowsAsync<LlmStatusException>(() => RunAsync(new(net, net, net), new(want, want, want), 3, 3)));
    }

    [Fact]
    public Task Cancelled_token_stops() =>
        Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(new(new OperationCanceledException()), new(), 1, 0, new CancellationToken(true)));
}
