namespace AutoSendCv.Domain;

/// <summary>
/// Uma vaga que a LLM confirmou como compatível. Index é a posição na lista enviada à LLM; VacancyId
/// é preenchido pelo orquestrador a partir dele e é o que identifica a vaga de verdade.
/// </summary>
public record Match
{
    public int Index { get; set; }
    public string VacancyId { get; set => field = value ?? ""; } = "";

    /// <summary>
    /// O cargo como escrito no anúncio. É o único texto da LLM que chega ao recrutador, então o prompt
    /// pede uma transcrição, não uma interpretação.
    /// </summary>
    // Os setters trocam null por "": a LLM às vezes devolve null num campo que não achou.
    public string Role { get; set => field = value ?? ""; } = "";
    public string Reason { get; set => field = value ?? ""; } = "";
    public string ContactType { get; set => field = value ?? ""; } = "";
    public string ContactTarget { get; set => field = value ?? ""; } = "";

    /// <summary>
    /// Nasce "Enfileirado" e é atualizado conforme os envios acontecem: o POST /match responde antes de
    /// enviar, então a confirmação vem por GET /api/v1/matches/{id}.
    /// </summary>
    public string Status { get; set => field = value ?? ""; } = "";
}

/// <summary>A resposta estruturada da LLM.</summary>
public record MatchResult
{
    public List<Match> Matches { get; set => field = value ?? []; } = [];
}

/// <summary>O resultado de uma execução de match de currículo.</summary>
public record ProcessResult
{
    public List<Match> Matches { get; init; } = [];
    public long DurationMs { get; init; }
    public string Status { get; init; } = "";
}

public record MatchRecord(string Id, DateTimeOffset CreatedAt, ProcessResult Result);

public interface ILlmService
{
    Task<MatchResult> MatchResumeAsync(string fileB64, string fileMime, IReadOnlyList<string> vacancies, CancellationToken ct);
    Task<List<float[]>> GetEmbeddingsAsync(IReadOnlyList<string> texts, CancellationToken ct);
    Task<string> ExtractTextAsync(string fileB64, string fileMime, CancellationToken ct);
}

/// <summary>
/// Resposta não-200 de um provedor de LLM; o código HTTP deixa o fallback decidir se vale tentar de novo.
/// </summary>
public class LlmStatusException(string provider, int code, string body)
    : Exception($"{provider} api returned status code {code}: {body}")
{
    public string Provider { get; } = provider;
    public int Code { get; } = code;
}

public interface IOrchestrator
{
    void ClearVacancies();
    Task<int> PopulateVacancyTextsAsync(IReadOnlyList<string> texts, CancellationToken ct);
    List<Vacancy> ListVacancies();
    void DeleteVacancy(string id);
    Task<ProcessResult> MatchResumeAsync(string fileB64, string fileMime, string candidateEmail, string candidatePhone, CancellationToken ct);

    /// <summary>Roda o match de cada perfil ativo com o currículo já guardado.</summary>
    Task<int> MatchStoredProfilesAsync(CancellationToken ct);
    List<MatchRecord> ListMatches();

    /// <exception cref="KeyNotFoundException">O ID não existe.</exception>
    MatchRecord GetMatch(string id);

    /// <exception cref="KeyNotFoundException">O ID não existe.</exception>
    void DeleteMatch(string id);
}
