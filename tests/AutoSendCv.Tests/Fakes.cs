using AutoSendCv.Domain;
using AutoSendCv.Infra.Db;

namespace AutoSendCv.Tests;

/// <summary>Diretório temporário apagado no fim do teste.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("autosendcv-").FullName;
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public Database Db() => new(File("test.db"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(Path, recursive: true);
    }
}

public static class TestData
{
    public static string ImageOnlyPdfB64() =>
        Convert.ToBase64String(File.ReadAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, "test_data", "pdf_so_imagem.pdf")));

    public static async Task WaitForAsync(Func<bool> condition, string message)
    {
        for (var i = 0; i < 400 && !condition(); i++) await Task.Delay(5);
        Assert.True(condition(), message);
    }
}

public class FakeLlm : ILlmService
{
    public Func<IReadOnlyList<string>, MatchResult> Match { get; init; } = _ => new MatchResult();
    public Func<IReadOnlyList<string>, List<float[]>> Embed { get; init; } = texts => [.. texts.Select(_ => new[] { 1f })];
    public Func<string, string> Extract { get; init; } = _ => "currículo texto";

    public Task<MatchResult> MatchResumeAsync(string fileB64, string fileMime, IReadOnlyList<string> vacancies, CancellationToken ct) => Task.FromResult(Match(vacancies));
    public Task<List<float[]>> GetEmbeddingsAsync(IReadOnlyList<string> texts, CancellationToken ct) => Task.FromResult(Embed(texts));
    public Task<string> ExtractTextAsync(string fileB64, string fileMime, CancellationToken ct) => Task.FromResult(Extract(fileB64));
}

public class FakeVectorStore : IVectorStore
{
    public bool Cleared { get; private set; }
    public string? Deleted { get; private set; }
    public List<string> Added { get; } = [];
    public HashSet<string> Existing { get; init; } = [];
    public List<Vacancy> Vacancies { get; init; } = [new(0, "vaga 1", "vac_aaa", 0.91f), new(1, "vaga 2", "vac_bbb", 0.72f)];

    public void Clear() => Cleared = true;
    public HashSet<string> ExistingVacancyIds(IReadOnlyCollection<string> ids) => Existing;
    public void AddVacancies(IReadOnlyList<string> vacancies, IReadOnlyList<float[]> embeddings) => Added.AddRange(vacancies);
    public List<Vacancy> SearchSimilarity(float[] queryEmbedding, int limit, float threshold) => [.. Vacancies];
    public List<Vacancy> ListVacancies() => Vacancies;
    public void DeleteVacancy(string id) => Deleted = id;
}

public class FakeCredentials : ICredentialsRepository
{
    public List<EmailCredentials> Saved { get; init; } = [];
    public Exception? SaveError { get; init; }

    public void SaveEmailCredentials(EmailCredentials creds)
    {
        Saved.Add(creds);
        if (SaveError is not null) throw SaveError;
    }

    public EmailCredentials GetEmailCredentials(string email) =>
        Saved.FirstOrDefault(c => c.Email == email) ?? throw new KeyNotFoundException($"credentials not found for email: {email}");
    public void DeleteEmailCredentials(string email) => Saved.RemoveAll(c => c.Email == email);
    public List<EmailCredentials> ListEmailCredentials() => Saved;
}

public class FakeEmail(Func<string, string, Task> send) : IEmailService
{
    public Task SendEmailAsync(string to, string subject, string body, string attachmentB64, string attachmentName, CancellationToken ct) => send(to, attachmentB64);
}

public class FakeWhatsApp(Func<string, string, byte[], Task>? send = null) : IWhatsAppSender
{
    public Task SendDocumentAsync(string phoneSender, string to, string caption, byte[] file, string filename, CancellationToken ct) =>
        send?.Invoke(phoneSender, to, file) ?? Task.CompletedTask;
}

public class FakeOrchestrator : IOrchestrator
{
    public int Calls, Clears, AutoMatches;
    public Exception? PopulateError { get; set; }
    public Exception? ListError { get; init; }
    public string? DeletedVacancy { get; private set; }
    public string? DeletedMatch { get; private set; }
    public string? MatchedFile { get; private set; }

    public void ClearVacancies() => Clears++;
    public Task<int> PopulateVacancyTextsAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        return PopulateError is null ? Task.FromResult(texts.Count) : Task.FromException<int>(PopulateError);
    }
    public List<Vacancy> ListVacancies() => ListError is null ? [new(0, "vaga 1", "vac_1", 0)] : throw ListError;
    public void DeleteVacancy(string id) => DeletedVacancy = id;
    public Task<ProcessResult> MatchResumeAsync(string fileB64, string fileMime, string candidateEmail, string candidatePhone, CancellationToken ct)
    {
        MatchedFile = fileB64;
        return Task.FromResult(new ProcessResult { Status = "success" });
    }
    public Task<int> MatchStoredProfilesAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref AutoMatches);
        return Task.FromResult(0);
    }
    public List<MatchRecord> ListMatches() => [new("match_1", DateTimeOffset.Now, new ProcessResult { Status = "success" })];
    public MatchRecord GetMatch(string id) => throw new KeyNotFoundException($"match {id} not found");
    public void DeleteMatch(string id) => DeletedMatch = id;
}
