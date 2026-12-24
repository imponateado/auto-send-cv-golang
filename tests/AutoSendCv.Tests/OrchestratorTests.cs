using AutoSendCv.Domain;
using AutoSendCv.Infra.Db;
using AutoSendCv.Services;

namespace AutoSendCv.Tests;

public class OrchestratorTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly CandidateRepository _candidates;

    public OrchestratorTests() => _candidates = new CandidateRepository(_dir.Db());
    public void Dispose() => _dir.Dispose();

    private Orchestrator Create(FakeLlm? llm = null, FakeVectorStore? store = null, FakeCredentials? credentials = null, FakeWhatsApp? whatsApp = null, IEmailService? email = null) =>
        new(llm ?? new(), llm ?? new(), store ?? new(), credentials ?? new(), _candidates, whatsApp ?? new()) { NewEmailService = _ => email! };

    private static MatchResult WhatsAppMatches(IReadOnlyList<string> vacancies) => new()
    {
        Matches = [.. vacancies.Select((_, i) => new Match { Index = i, ContactType = "whatsapp", ContactTarget = "5511999999999" })],
    };

    private void AddProfile(string id, string resume, bool active = true) =>
        _candidates.SaveProfile(new() { Id = id, Email = id, ResumeB64 = resume, ResumeMime = "application/pdf", Active = active });

    [Fact]
    public async Task Populate_embeds_only_new_vacancies()
    {
        var store = new FakeVectorStore { Existing = [Vacancy.IdOf("vaga 1")] };
        List<string> embedded = [];
        var llm = new FakeLlm { Embed = texts => { embedded.AddRange(texts); return [.. texts.Select(_ => new[] { 1f })]; } };
        Assert.Equal(1, await Create(llm, store).PopulateVacancyTextsAsync(["vaga 1", "  ", "vaga 2"], default));
        Assert.Equal(["vaga 2"], store.Added);
        Assert.Equal(["search_document: vaga 2"], embedded); // o prefixo vai só para o modelo
    }

    // GET /vacancies precisa responder com o Ollama fora do ar.
    [Fact]
    public void Store_operations_do_not_touch_the_embedding_service()
    {
        var store = new FakeVectorStore();
        var orchestrator = Create(new FakeLlm { Embed = _ => throw new Exception("fora do ar") }, store);
        Assert.Equal(2, orchestrator.ListVacancies().Count);
        orchestrator.DeleteVacancy("vac_123");
        orchestrator.ClearVacancies();
        Assert.Equal(("vac_123", true), (store.Deleted, store.Cleared));
    }

    [Fact]
    public async Task Match_returns_before_sending_and_history_gets_the_outcome()
    {
        // Os envios ficam travados até o release: a resposta tem que voltar com eles pendentes.
        var release = new TaskCompletionSource();
        var sent = new System.Collections.Concurrent.ConcurrentBag<string>();
        var llm = new FakeLlm
        {
            Match = _ => new() { Matches = [
                new() { Index = 0, ContactType = "email", ContactTarget = "rh@empresa.com" },
                new() { Index = 1, ContactType = "whatsapp", ContactTarget = "5511999999999" },
                new() { Index = 1, ContactType = "fax", ContactTarget = "1" },
                new() { Index = 7, ContactType = "email", ContactTarget = "fora@escopo.com" }] },
        };
        var orchestrator = Create(llm,
            credentials: new() { Saved = [new("test@gmail.com", "google", "r", "i", "s")] },
            email: new FakeEmail(async (to, b64) => { await release.Task; sent.Add($"email {to} {b64}"); }),
            whatsApp: new(async (from, to, file) => { await release.Task; sent.Add($"wa {from} {to} {System.Text.Encoding.UTF8.GetString(file)}"); }));

        var result = await orchestrator.MatchResumeAsync("aGVsbG8=", "application/pdf", "test@gmail.com", "5511888888888", default);
        Assert.Equal(["vac_aaa", "vac_bbb", "vac_bbb"], result.Matches.Select(m => m.VacancyId));
        Assert.Equal(["Enfileirado", "Enfileirado", "Não disparado (tipo de contato desconhecido: 'fax')"], result.Matches.Select(m => m.Status));
        Assert.Empty(sent);

        release.SetResult();
        await orchestrator.Dispatcher.StopAsync();
        Assert.Equal(["email rh@empresa.com aGVsbG8=", "wa 5511888888888 5511999999999 hello"], sent.Order());
        Assert.Equal(["Sucesso (enviado)", "Sucesso (enviado)"], Assert.Single(orchestrator.ListMatches()).Result.Matches.Take(2).Select(m => m.Status));
        Assert.Equal("Enfileirado", result.Matches[0].Status); // o devolvido é uma cópia
        Assert.Equal(["vac_aaa", "vac_bbb"], _candidates.AppliedVacancyIds("test@gmail.com").Order());
    }

    [Fact]
    public async Task Missing_channel_is_not_sent_nor_marked_as_applied()
    {
        var llm = new FakeLlm { Match = _ => new() { Matches = [new() { Index = 0, ContactType = "email", ContactTarget = "rh@x.com" }, new() { Index = 1, ContactType = "whatsapp", ContactTarget = "55" }] } };
        var result = await Create(llm).MatchResumeAsync("aGVsbG8=", "application/pdf", "sem@conta.com", "", default);
        Assert.StartsWith("Não disparado (sem credenciais OAuth2 para sem@conta.com", result.Matches[0].Status);
        Assert.Equal("Não disparado (telefone do candidato não fornecido)", result.Matches[1].Status);
        Assert.Empty(_candidates.AppliedVacancyIds("sem@conta.com"));
    }

    [Fact]
    public async Task Already_applied_vacancies_are_filtered_before_the_llm()
    {
        _candidates.MarkApplied("eu@example.com", ["vac_aaa"]);
        IReadOnlyList<string> seen = [];
        var orchestrator = Create(new FakeLlm { Match = v => { seen = v; return WhatsAppMatches(v); } });
        var result = await orchestrator.MatchResumeAsync("Zm9v", "application/pdf", "eu@example.com", "5511999999999", default);
        Assert.Equal(["vaga 2"], seen);
        Assert.Equal("vac_bbb", Assert.Single(result.Matches).VacancyId);

        // Na segunda rodada não sobra vaga nova e a LLM não é chamada.
        seen = [];
        Assert.Empty((await orchestrator.MatchResumeAsync("Zm9v", "application/pdf", "eu@example.com", "5511999999999", default)).Matches);
        Assert.Empty(seen);
    }

    [Fact]
    public async Task History_can_be_read_and_deleted()
    {
        var orchestrator = Create();
        await orchestrator.MatchResumeAsync("aGVsbG8=", "application/pdf", "", "", default);
        var id = Assert.Single(orchestrator.ListMatches()).Id;
        Assert.Equal("success", orchestrator.GetMatch(id).Result.Status);
        orchestrator.DeleteMatch(id);
        Assert.Throws<KeyNotFoundException>(() => orchestrator.GetMatch(id));
        Assert.Throws<KeyNotFoundException>(() => orchestrator.DeleteMatch(id));
    }

    [Fact]
    public async Task Stored_profiles_skip_inactive_and_survive_a_bad_resume()
    {
        AddProfile("a-ruim@x.com", "cv-corrompido");
        AddProfile("b-bom@x.com", "cv-ok");
        AddProfile("c-pausado@x.com", "cv-pausado", active: false);
        List<string> extracted = [];
        var llm = new FakeLlm { Extract = f => { extracted.Add(f); return f == "cv-corrompido" ? throw new Exception("unexpected delimiter ')'") : "currículo"; } };
        Assert.Equal(1, await Create(llm, new() { Vacancies = [] }).MatchStoredProfilesAsync(default));
        Assert.Equal(["cv-corrompido", "cv-ok"], extracted);
    }

    [Fact]
    public async Task Concurrent_stored_profile_run_is_skipped()
    {
        AddProfile("eu@example.com", "cv");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var orchestrator = Create(new FakeLlm { Extract = _ => { entered.Set(); release.Wait(); return "cv"; } }, new() { Vacancies = [] });
        var first = Task.Run(() => orchestrator.MatchStoredProfilesAsync(default));
        entered.Wait();
        Assert.Equal(0, await orchestrator.MatchStoredProfilesAsync(default));
        release.Set();
        Assert.Equal(1, await first);
    }
}
