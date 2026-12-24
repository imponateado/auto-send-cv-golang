using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AutoSendCv.Handlers;
using AutoSendCv.Infra.Db;
using AutoSendCv.Prompt;
using AutoSendCv.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace AutoSendCv.Tests;

/// <summary>O pipeline HTTP real, com as rotas pedidas, sem abrir porta.</summary>
public sealed class TestApp : IAsyncDisposable
{
    private readonly WebApplication _app;
    public HttpClient Client { get; }

    public TestApp(Action<IEndpointRouteBuilder> routes, string baseAddress = "http://localhost")
    {
        _app = WebApp.Build([], "http://localhost", routes, w => w.UseTestServer());
        _app.Start();
        Client = _app.GetTestServer().CreateClient();
        Client.BaseAddress = new Uri(baseAddress);
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

[Collection("MatchPrompt")]
public class HandlerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _oldPrompt = MatchPrompt.MatchFile;

    public HandlerTests() => MatchPrompt.MatchFile = _dir.File("MatchPrompt.MD");

    public void Dispose()
    {
        MatchPrompt.MatchFile = _oldPrompt;
        _dir.Dispose();
    }

    private static StringContent Body(string json, string mime = "application/json") => new(json, Encoding.UTF8, mime);

    private static async Task<JsonNode> JsonAsync(HttpResponseMessage response, HttpStatusCode want = HttpStatusCode.OK)
    {
        Assert.Equal(want, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    [Fact]
    public async Task Cors_preflight_and_embedded_pages()
    {
        await using var app = new TestApp(new ProcessorHandler(new FakeOrchestrator()).MapRoutes);
        var preflight = await app.Client.SendAsync(new(HttpMethod.Options, "/api/v1/vacancies"));
        Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
        Assert.Equal("*", preflight.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.True(preflight.Headers.Contains("Access-Control-Allow-Methods"));

        Assert.Contains("<html", await app.Client.GetStringAsync("/"));
        Assert.Contains("apiBase", await app.Client.GetStringAsync("/app.js"));
        Assert.Contains("{", await app.Client.GetStringAsync("/styles.css"));
        Assert.Contains("swagger-ui", await app.Client.GetStringAsync("/swagger/index.html"));
        Assert.NotNull(JsonNode.Parse(await app.Client.GetStringAsync("/swagger/doc.json"))!["paths"]!["/api/v1/match"]);
    }

    [Fact]
    public async Task Vacancies_and_matches()
    {
        var orchestrator = new FakeOrchestrator();
        await using var app = new TestApp(new ProcessorHandler(orchestrator).MapRoutes);

        Assert.Equal("success", (string?)(await JsonAsync(await app.Client.PostAsync("/api/v1/vacancies/clear", null)))["status"]);
        Assert.Equal(1, orchestrator.Clears);
        Assert.Equal("""[{"index":0,"text":"vaga 1","id":"vac_1","score":0}]""", await app.Client.GetStringAsync("/api/v1/vacancies"));
        await JsonAsync(await app.Client.DeleteAsync("/api/v1/vacancies/vac_abc123"));
        Assert.Equal("vac_abc123", orchestrator.DeletedVacancy);

        Assert.Equal("match_1", (string?)(await JsonAsync(await app.Client.GetAsync("/api/v1/matches")))[0]!["id"]);
        Assert.Equal("match missing not found", (string?)(await JsonAsync(await app.Client.GetAsync("/api/v1/matches/missing"), HttpStatusCode.NotFound))["error"]);
        await JsonAsync(await app.Client.DeleteAsync("/api/v1/matches/match_1"));
        Assert.Equal("match_1", orchestrator.DeletedMatch);
    }

    [Fact]
    public async Task Store_failure_is_a_json_500()
    {
        await using var app = new TestApp(new ProcessorHandler(new FakeOrchestrator { ListError = new Exception("disco cheio") }).MapRoutes);
        var error = await JsonAsync(await app.Client.GetAsync("/api/v1/vacancies"), HttpStatusCode.InternalServerError);
        Assert.Equal(("error", "Failed to list vacancies: disco cheio"), ((string?)error["status"], (string?)error["error"]));
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/x-www-form-urlencoded")] // o que o curl -d manda sem -H
    public async Task Match_accepts_a_data_url(string mime)
    {
        var orchestrator = new FakeOrchestrator();
        await using var app = new TestApp(new ProcessorHandler(orchestrator).MapRoutes);
        var result = await JsonAsync(await app.Client.PostAsync("/api/v1/match", Body("""{"file_base64":"data:application/pdf;base64,aGVs bG8="}""", mime)));
        Assert.Equal("success", (string?)result["status"]);
        Assert.Equal("aGVsbG8=", orchestrator.MatchedFile);
    }

    [Theory]
    [InlineData("{", "Invalid JSON payload")]
    [InlineData("", "Invalid JSON payload")]
    [InlineData("{}", "file_base64")]
    public async Task Bad_match_body_is_a_json_400(string body, string message)
    {
        await using var app = new TestApp(new ProcessorHandler(new FakeOrchestrator()).MapRoutes);
        Assert.Contains(message, (string?)(await JsonAsync(await app.Client.PostAsync("/api/v1/match", Body(body)), HttpStatusCode.BadRequest))["error"]);
    }

    [Fact]
    public async Task Candidates()
    {
        var repo = new CandidateRepository(_dir.Db());
        await using var app = new TestApp(new CandidateHandler(repo).MapRoutes);

        await JsonAsync(await app.Client.PostAsync("/api/v1/candidates", Body("""{"file_base64":"aGVsbG8="}""")), HttpStatusCode.BadRequest);
        await JsonAsync(await app.Client.PostAsync("/api/v1/candidates", Body("""{"email":"a@x.com"}""")), HttpStatusCode.BadRequest);
        await JsonAsync(await app.Client.PostAsync("/api/v1/candidates", Body("""{"email":"a@x.com","file_base64":"%%%"}""")), HttpStatusCode.BadRequest);

        var saved = await app.Client.PostAsync("/api/v1/candidates", Body("""{"email":" a@x.com ","file_base64":"data:application/pdf;base64,aGVsbG8="}"""));
        Assert.DoesNotContain("aGVsbG8", await saved.Content.ReadAsStringAsync()); // o PDF não volta na resposta
        Assert.True((bool)(await JsonAsync(saved))["active"]!);
        Assert.Equal("aGVsbG8=", repo.GetProfile("a@x.com")!.ResumeB64);

        await JsonAsync(await app.Client.PutAsync("/api/v1/candidates/a@x.com/message", Body("""{"candidate_name":"Ana","message_template":"{saudacao}, {nome}"}""")));
        await JsonAsync(await app.Client.PutAsync("/api/v1/candidates/a@x.com/message", Body("""{"message_template":"oi {nmoe}"}""")), HttpStatusCode.BadRequest);
        Assert.Equal("{saudacao}, {nome}", repo.GetProfile("a@x.com")!.MessageTemplate);
        await JsonAsync(await app.Client.PutAsync("/api/v1/candidates/ninguem/message", Body("{}")), HttpStatusCode.NotFound);

        Assert.Equal(5, (await JsonAsync(await app.Client.GetAsync("/api/v1/candidates/default-message")))["variables"]!.AsArray().Count);
        await JsonAsync(await app.Client.DeleteAsync("/api/v1/candidates/a%40x.com"));
        Assert.Empty(repo.ListProfiles());
    }

    [Fact]
    public async Task Credentials_never_leak_secrets()
    {
        var repo = new FakeCredentials();
        await using var app = new TestApp(new CredentialsHandler(repo, null!).MapRoutes);
        const string body = """{"email":"a@example.com","provider":"Google","refresh_token":"should-not-leak","client_id":"i","client_secret":"should-not-leak"}""";
        await JsonAsync(await app.Client.PostAsync("/api/v1/credentials", Body(body)));
        await JsonAsync(await app.Client.PostAsync("/api/v1/credentials", Body(body.Replace("Google", "yahoo"))), HttpStatusCode.BadRequest);
        await JsonAsync(await app.Client.PostAsync("/api/v1/credentials", Body("""{"email":"a@example.com"}""")), HttpStatusCode.BadRequest);

        Assert.Equal("""[{"email":"a@example.com","provider":"google"}]""", await app.Client.GetStringAsync("/api/v1/credentials"));
        Assert.Equal("""{"email":"a@example.com","provider":"google"}""", await app.Client.GetStringAsync("/api/v1/credentials/a@example.com"));
        await JsonAsync(await app.Client.GetAsync("/api/v1/credentials/missing@example.com"), HttpStatusCode.NotFound);
        await JsonAsync(await app.Client.GetAsync("/api/v1/whatsapp/qr"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Group_status_omits_what_never_ran()
    {
        var watcher = new GroupWatcher(new GroupWatchRepository(_dir.Db()), null!, new FakeOrchestrator(), null);
        await using var app = new TestApp(new GroupWatchHandler(watcher).MapRoutes);
        Assert.Equal("""{"last_count":0,"pending_count":0}""", await app.Client.GetStringAsync("/api/v1/whatsapp/groups/status"));
        Assert.Equal(0, (int?)(await JsonAsync(await app.Client.PostAsync("/api/v1/whatsapp/groups/flush", null)))["items_processed"]);
        Assert.NotNull((await JsonAsync(await app.Client.GetAsync("/api/v1/whatsapp/groups/status")))["last_run"]);
    }

    [Fact]
    public async Task Prompt_is_read_from_and_saved_to_the_file()
    {
        await using var app = new TestApp(new PromptHandler().MapRoutes);
        var got = await JsonAsync(await app.Client.GetAsync("/api/v1/match-prompt"));
        Assert.Equal((MatchPrompt.DefaultMatch, MatchPrompt.DefaultMatch, 20000), ((string?)got["content"], (string?)got["default"], (int?)got["max_length"]));

        File.WriteAllText(MatchPrompt.MatchFile, "editado no bloco de notas {vagas}");
        Assert.Equal("editado no bloco de notas {vagas}", (string?)(await JsonAsync(await app.Client.GetAsync("/api/v1/match-prompt")))["content"]);

        await JsonAsync(await app.Client.PutAsJsonAsync("/api/v1/match-prompt", new { content = "Só remoto. {curriculo} {vagas}" }));
        await JsonAsync(await app.Client.PutAsJsonAsync("/api/v1/match-prompt", new { content = "{curiculo}" }), HttpStatusCode.BadRequest);
        await JsonAsync(await app.Client.PutAsync("/api/v1/match-prompt", Body("{")), HttpStatusCode.BadRequest);
        Assert.Equal("Só remoto. {curriculo} {vagas}", File.ReadAllText(MatchPrompt.MatchFile));
    }
}
