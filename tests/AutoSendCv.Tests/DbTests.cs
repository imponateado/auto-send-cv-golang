using AutoSendCv.Domain;
using AutoSendCv.Infra.Db;

namespace AutoSendCv.Tests;

public class DbTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Candidate_profile_round_trip_and_history()
    {
        var repo = new CandidateRepository(_dir.Db());
        repo.SaveProfile(new() { Id = "eu@example.com", Email = "eu@example.com", Phone = "5511999999999", ResumeB64 = "JVBERi0=", ResumeMime = "application/pdf", Active = true });
        var got = Assert.Single(repo.ListProfiles());
        Assert.Equal(("JVBERi0=", true, "5511999999999"), (got.ResumeB64, got.Active, got.Phone));
        Assert.True((DateTimeOffset.Now - got.UpdatedAt).Duration() < TimeSpan.FromMinutes(1));

        repo.SaveProfile(new() { Id = "eu@example.com", Email = "eu@example.com", ResumeB64 = "bm92bw==", ResumeMime = "application/pdf" });
        got = Assert.Single(repo.ListProfiles());
        Assert.Equal(("bm92bw==", false), (got.ResumeB64, got.Active));

        // Reenviar o PDF não pode apagar a mensagem configurada.
        Assert.True(repo.UpdateMessage("eu@example.com", "Ana", "5561900000000", "{saudacao}, {nome}"));
        repo.SaveProfile(got);
        Assert.Equal(("Ana", "{saudacao}, {nome}"), (repo.GetProfile("eu@example.com")!.CandidateName, repo.GetProfile("eu@example.com")!.MessageTemplate));
        Assert.False(repo.UpdateMessage("ninguem", "", "", ""));
        Assert.Null(repo.GetProfile("ninguem"));

        repo.MarkApplied("eu@example.com", ["vac_a", "vac_b"]);
        repo.MarkApplied("eu@example.com", ["vac_a"]);
        Assert.Equal(["vac_a", "vac_b"], repo.AppliedVacancyIds("eu@example.com").Order());
        Assert.Empty(repo.AppliedVacancyIds("outro@example.com"));

        // Recadastrar o currículo não pode reabrir as vagas já candidatadas.
        repo.DeleteProfile("eu@example.com");
        Assert.Empty(repo.ListProfiles());
        Assert.Equal(2, repo.AppliedVacancyIds("eu@example.com").Count);
    }

    // Banco criado pela versão em Go antes das colunas de mensagem precisa ser migrado, não recriado.
    [Fact]
    public void Migrates_old_candidate_schema()
    {
        var db = _dir.Db();
        db.Execute("""
            CREATE TABLE candidate_profiles (id TEXT PRIMARY KEY, email TEXT NOT NULL DEFAULT '', phone TEXT NOT NULL DEFAULT '', resume_b64 TEXT NOT NULL, resume_mime TEXT NOT NULL, active INTEGER NOT NULL DEFAULT 1, updated_at DATETIME NOT NULL);
            INSERT INTO candidate_profiles VALUES ('a@x.com', 'a@x.com', '', 'JVBERi0=', 'application/pdf', 1, '2026-10-07 22:47:17');
            """);
        for (var i = 0; i < 2; i++)
            Assert.Equal("JVBERi0=", new CandidateRepository(db).GetProfile("a@x.com")!.ResumeB64);
    }

    [Theory]
    [InlineData("2026-10-16 21:06:12.231457149 -0300 -03 m=+42799.290964072", "2026-10-16T21:06:12.2314571-03:00")]
    [InlineData("2026-10-31 08:52:23 -0300 -03", "2026-10-31T08:52:23-03:00")]
    [InlineData("2026-10-31 08:52:23.5 +0000 UTC", "2026-10-31T08:52:23.5+00:00")]
    [InlineData("2026-10-07 22:47:17", "2026-10-07T22:47:17+00:00")]
    [InlineData("2026-12-24 19:00:00.1234567-03:00", "2026-12-24T19:00:00.1234567-03:00")]
    public void Reads_times_written_by_go(string stored, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), Database.ParseTime(stored));

    [Fact]
    public void Archives_messages_once_and_already_processed()
    {
        var db = _dir.Db();
        var repo = new GroupWatchRepository(db);
        repo.ArchiveMessages([]);

        var received = new DateTimeOffset(2026, 10, 31, 8, 0, 0, TimeSpan.FromHours(-3));
        BufferedMessage[] messages =
        [
            new() { MessageId = "m1", Phone = "55", GroupJid = "g@g.us", SenderJid = "s", Text = "vaga A", ReceivedAt = received },
            new() { MessageId = "m2", Phone = "55", GroupJid = "g@g.us", SenderJid = "s", Text = "vaga B", ReceivedAt = received },
        ];
        repo.ArchiveMessages(messages);
        repo.ArchiveMessages(messages);

        var rows = db.Query("SELECT text, received_at, processed_at IS NULL FROM group_message_buffer ORDER BY message_id;",
            r => (Text: r.GetString(0), Received: Database.ParseTime(r.GetString(1)), Unprocessed: r.GetBoolean(2)));
        Assert.Equal([("vaga A", received, false), ("vaga B", received, false)], rows);
    }

    [Fact]
    public void Watched_groups_are_replaced_per_phone()
    {
        var repo = new GroupWatchRepository(_dir.Db());
        repo.SetWatchedGroups("1", [new("a@g.us", "A"), new("b@g.us", "B")]);
        repo.SetWatchedGroups("2", [new("c@g.us", "C")]);
        repo.SetWatchedGroups("1", [new("b@g.us", "B")]);
        Assert.Equal("b@g.us", Assert.Single(repo.ListWatchedGroups("1")).GroupJid);
        Assert.Equal(["1", "2"], repo.ListAllWatchedPhones().Order());
    }

    [Fact]
    public void Credentials_round_trip()
    {
        var repo = new CredentialsRepository(_dir.Db());
        Assert.Empty(repo.ListEmailCredentials());
        EmailCredentials a = new("a@example.com", "google", "ref-a", "id-a", "secret-a"), b = new("b@example.com", "microsoft", "ref-b", "id-b", "secret-b");
        repo.SaveEmailCredentials(a);
        repo.SaveEmailCredentials(b);
        Assert.Equal([a, b], repo.ListEmailCredentials().OrderBy(c => c.Email));
        Assert.Equal(a, repo.GetEmailCredentials("a@example.com"));
        repo.DeleteEmailCredentials("a@example.com");
        Assert.Throws<KeyNotFoundException>(() => repo.GetEmailCredentials("a@example.com"));
    }

    // Se o round-trip corromper o vetor, a busca vira ruído e nada estoura.
    [Fact]
    public void Embedding_round_trip()
    {
        float[] want = [0, 1, -1, 0.5f, -0.0001f, float.MaxValue, 1.1754944e-38f];
        Assert.Equal(want, VacancyStore.DecodeEmbedding(VacancyStore.EncodeEmbedding(want)));
        Assert.Equal([0, 0, 0x80, 0x3f], VacancyStore.EncodeEmbedding([1f])); // little-endian, igual ao Go
        Assert.Throws<InvalidDataException>(() => VacancyStore.DecodeEmbedding([1, 2, 3]));
    }

    [Theory]
    [InlineData(new[] { 1f, 2, 3 }, new[] { 1f, 2, 3 }, 1)]
    [InlineData(new[] { 1f, 0 }, new[] { 0f, 1 }, 0)]
    [InlineData(new[] { 1f, 0 }, new[] { -1f, 0 }, -1)]
    [InlineData(new[] { 1f, 1 }, new[] { 5f, 5 }, 1)]
    [InlineData(new[] { 1f, 2 }, new[] { 1f, 2, 3 }, 0)]
    [InlineData(new float[0], new float[0], 0)]
    [InlineData(new[] { 0f, 0 }, new[] { 1f, 1 }, 0)]
    public void Cosine_similarity(float[] a, float[] b, float want) => Assert.Equal(want, VacancyStore.CosineSimilarity(a, b), 1e-6f);

    [Fact]
    public void Search_ranks_filters_and_limits()
    {
        var store = new VacancyStore(_dir.Db());
        store.AddVacancies(["longe", "meio", "perto"], [[0, 0, 1], [1, 1, 0], [1, 0, 0]]);

        var got = store.SearchSimilarity([1, 0, 0], 10, 0.5f);
        Assert.Equal([(0, "perto"), (1, "meio")], got.Select(v => (v.Index, v.Text)));
        Assert.Equal("perto", Assert.Single(store.SearchSimilarity([1, 0, 0], 1, 0.5f)).Text);
        Assert.Single(store.SearchSimilarity([1, 0, 0], 10, 0.99f));
        Assert.Equal(3, store.SearchSimilarity([1, 0, 0], 0, 0).Count);
    }

    [Fact]
    public void Vacancies_are_deduplicated_listed_and_deleted()
    {
        var store = new VacancyStore(_dir.Db());
        Assert.Empty(store.ListVacancies());
        Assert.Empty(store.ExistingVacancyIds([]));
        Assert.Throws<ArgumentException>(() => store.AddVacancies(["a", "b"], [[1f]]));

        store.AddVacancies(["vaga a", "vaga b"], [[1, 0], [0, 1]]);
        store.AddVacancies(["vaga b"], [[0, 1]]);
        Assert.Equal(2, store.ListVacancies().Count);

        var present = Vacancy.IdOf("vaga a");
        Assert.Equal(present, Vacancy.IdOf("  vaga a  "));
        // Mais ids que um bloco do IN (...).
        Assert.Equal([present], store.ExistingVacancyIds([.. Enumerable.Range(0, 1200).Select(i => $"vac_{i}"), present]));

        store.DeleteVacancy(present);
        Assert.Equal("vaga b", Assert.Single(store.ListVacancies()).Text);
        store.Clear();
        Assert.Empty(store.ListVacancies());
    }

    // O mesmo id da versão em Go: é o que mantém válido o histórico de candidaturas existente.
    [Fact]
    public void Vacancy_id_matches_go() =>
        Assert.Equal("vac_f118307fe9e4fdf7dc27fb46303e8da1adf550ee5a7bada0d738f98da54d3109", Vacancy.IdOf(" Vaga: Dev Go – São Paulo\n"));
}
