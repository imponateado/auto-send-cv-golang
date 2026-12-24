using System.Diagnostics;
using System.Globalization;
using AutoSendCv.Config;
using AutoSendCv.Domain;
using AutoSendCv.Infra.Email;

namespace AutoSendCv.Services;

public class Orchestrator : IOrchestrator
{
    // Prefixos de tarefa do modelo de embedding. O nomic-embed-text é treinado com eles; sem os prefixos a
    // similaridade entre dois textos do mesmo assunto fica alta demais e o threshold não separa nada.
    private const string DefaultDocPrefix = "search_document: ";
    private const string DefaultQueryPrefix = "search_query: ";

    private const string Queued = "Enfileirado";

    private readonly ILlmService _llm;
    private readonly ILlmService _embeddings;
    private readonly IVectorStore _vectorStore;
    private readonly ICredentialsRepository _credentials;
    private readonly ICandidateRepository _candidates;
    private readonly IWhatsAppSender _whatsApp;

    /// <summary>
    /// Histórico em memória, perdido num restart. O lock também protege o Status dos matches registrados: o
    /// dispatcher segue escrevendo nele depois que o registro foi devolvido.
    /// </summary>
    private readonly Dictionary<string, MatchRecord> _matches = [];
    private readonly SemaphoreSlim _autoMatchLock = new(1, 1);

    internal Func<EmailCredentials, IEmailService> NewEmailService { get; init; } = creds => new OAuthEmailService(creds);
    internal Dispatcher Dispatcher { get; }

    public Orchestrator(ILlmService llm, ILlmService embeddings, IVectorStore vectorStore,
        ICredentialsRepository credentials, ICandidateRepository candidates, IWhatsAppSender whatsApp)
    {
        (_llm, _embeddings, _vectorStore) = (llm, embeddings, vectorStore);
        (_credentials, _candidates, _whatsApp) = (credentials, candidates, whatsApp);
        Dispatcher = new Dispatcher(SendJobAsync);
    }

    /// <summary>Executa um job da fila, depois de o dispatcher esperar o intervalo do canal.</summary>
    private Task SendJobAsync(DispatchJob job, CancellationToken ct) => job.Channel switch
    {
        Dispatcher.Email => job.EmailService!.SendEmailAsync(job.Target, job.Subject, job.Body, job.FileB64, job.Filename, ct),
        Dispatcher.WhatsApp => _whatsApp.SendDocumentAsync(job.SenderPhone, job.Target, job.Body, Convert.FromBase64String(job.FileB64), job.Filename, ct),
        _ => throw new InvalidOperationException($"canal de envio desconhecido: \"{job.Channel}\""),
    };

    /// <summary>Definida e vazia desliga o prefixo, daí a checagem por presença em vez de por valor.</summary>
    private static string EmbeddingPrefix(string variable, string fallback) =>
        Environment.GetEnvironmentVariable(variable) ?? fallback;

    public void ClearVacancies() => _vectorStore.Clear();

    public List<Vacancy> ListVacancies() => _vectorStore.ListVacancies();

    public void DeleteVacancy(string id) => _vectorStore.DeleteVacancy(id);

    private void RecordMatch(ProcessResult result)
    {
        var id = $"match_{Guid.CreateVersion7():N}";
        lock (_matches) _matches[id] = new MatchRecord(id, DateTimeOffset.Now, result);
    }

    /// <summary>Cópia para leitura fora do lock. Chamar com o lock tomado.</summary>
    private static ProcessResult Snapshot(ProcessResult result) =>
        result with { Matches = [.. result.Matches.Select(m => m with { })] };

    public List<MatchRecord> ListMatches()
    {
        lock (_matches) return [.. _matches.Values.Select(r => r with { Result = Snapshot(r.Result) })];
    }

    public MatchRecord GetMatch(string id)
    {
        lock (_matches)
        {
            return _matches.TryGetValue(id, out var record)
                ? record with { Result = Snapshot(record.Result) }
                : throw new KeyNotFoundException($"match {id} not found");
        }
    }

    public void DeleteMatch(string id)
    {
        lock (_matches)
        {
            if (!_matches.Remove(id)) throw new KeyNotFoundException($"match {id} not found");
        }
    }

    /// <summary>Gera embeddings das vagas ainda não indexadas e as grava. Devolve quantas foram salvas.</summary>
    public async Task<int> PopulateVacancyTextsAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var candidates = texts.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => (Text: t, Id: Vacancy.IdOf(t))).ToList();
        if (candidates.Count == 0) return 0;

        var existing = _vectorStore.ExistingVacancyIds([.. candidates.Select(c => c.Id)]);
        var fresh = candidates.Where(c => !existing.Contains(c.Id)).Select(c => c.Text).ToList();
        if (fresh.Count == 0)
        {
            Log.Print("[Orchestrator] Todas as vagas fornecidas já existem no banco de dados local. Pulando geração de embeddings.");
            return 0;
        }

        var batchSize = int.TryParse(AppConfig.EnvOrDefault("OLLAMA_BATCH_SIZE", ""), out var size) && size > 0 ? size : 1000;
        Log.Print($"[Orchestrator] Das {texts.Count} vagas fornecidas, {fresh.Count} são novas. Gerando embeddings locais em lotes de {batchSize}...");

        // Só o texto mandado ao modelo leva o prefixo; o banco e a LLM recebem o texto original.
        var prefix = EmbeddingPrefix("EMBEDDING_DOC_PREFIX", DefaultDocPrefix);
        foreach (var batch in fresh.Chunk(batchSize))
        {
            var embeddings = await _embeddings.GetEmbeddingsAsync([.. batch.Select(t => prefix + t)], ct);
            _vectorStore.AddVacancies(batch, embeddings);
        }
        return fresh.Count;
    }

    /// <summary>
    /// Extrai o texto do currículo, busca vagas similares no banco vetorial, confirma os matches com a LLM
    /// e enfileira a candidatura de cada um. Volta antes dos envios.
    /// </summary>
    public async Task<ProcessResult> MatchResumeAsync(string fileB64, string fileMime, string candidateEmail, string candidatePhone, CancellationToken ct)
    {
        var start = DateTime.Now;
        var clock = Stopwatch.StartNew();
        var logFile = $"log_{start:yyyy-MM-dd_HH-mm-ss}.txt";
        Log.Print($"[Orchestrator] Iniciando matching do currículo. Log salvo em: {logFile}");
        if (fileMime == "") fileMime = "application/pdf";

        // Cada etapa que falha deixa o motivo no arquivo de execução antes de o erro subir.
        async Task<T> Step<T>(string failure, Func<Task<T>> run)
        {
            try
            {
                return await run();
            }
            catch (Exception e)
            {
                Log.Print($"[Orchestrator] {failure}: {e.Message}");
                ExecutionLog.WriteSkipped(logFile, start, $"{failure}: {e.Message}");
                throw new InvalidOperationException($"{failure}: {e.Message}", e);
            }
        }

        var resumeText = await Step("Erro ao extrair texto do currículo", () => _llm.ExtractTextAsync(fileB64, fileMime, ct));
        Log.Print($"[Orchestrator] Texto do currículo extraído ({resumeText.Length} caracteres). Preview:\n{ExecutionLog.Truncate(resumeText, 200)}");

        var embedding = await Step("Erro ao obter embedding do currículo", async () =>
        {
            var query = EmbeddingPrefix("EMBEDDING_QUERY_PREFIX", DefaultQueryPrefix) + resumeText;
            var result = await _embeddings.GetEmbeddingsAsync([query], ct);
            return result.Count > 0 ? result[0] : throw new InvalidDataException("embedding vazio");
        });

        var threshold = float.TryParse(AppConfig.EnvOrDefault("EMBEDDING_THRESHOLD", ""), CultureInfo.InvariantCulture, out var t) ? t : 0.35f;
        var vacancies = await Step("Erro na busca de similaridade",
            () => Task.FromResult(_vectorStore.SearchSimilarity(embedding, VacancyLimit(), threshold)));

        var candidateId = CandidateProfile.ProfileId(candidateEmail, candidatePhone);
        var skipped = 0;
        if (candidateId != "")
        {
            var applied = await Step("Erro ao carregar candidaturas anteriores",
                () => Task.FromResult(_candidates.AppliedVacancyIds(candidateId)));
            skipped = vacancies.RemoveAll(v => applied.Contains(v.Id));
            if (skipped > 0) Log.Print($"[Orchestrator] {skipped} vagas ignoradas: {candidateId} já se candidatou a elas.");
        }

        if (vacancies.Count == 0)
        {
            var reason = FormattableString.Invariant($"Nenhuma vaga nova compatível (threshold: {threshold:F2}, {skipped} vagas já candidatadas ignoradas).");
            Log.Print($"[Orchestrator] Fim de fluxo precoce: {reason}");
            ExecutionLog.WriteSkipped(logFile, start, reason);
            var empty = new ProcessResult { Status = "success", DurationMs = clock.ElapsedMilliseconds };
            RecordMatch(empty);
            return Snapshot(empty);
        }

        Log.Print($"[Orchestrator] Chamando validador da LLM para as {vacancies.Count} vagas pré-filtradas...");
        var confirmed = await Step("Erro no refino de matching LLM",
            () => _llm.MatchResumeAsync(fileB64, fileMime, [.. vacancies.Select(v => v.Text)], ct));

        var matches = new List<Match>();
        foreach (var match in confirmed.Matches)
        {
            if (match.Index < 0 || match.Index >= vacancies.Count)
            {
                Log.Print($"[Orchestrator] Aviso: LLM retornou índice fora do escopo ({match.Index})");
                continue;
            }
            matches.Add(match with { VacancyId = vacancies[match.Index].Id });
        }
        Log.Print($"[Orchestrator] LLM validou {matches.Count} matches finais.");

        var (emailService, emailUnavailable) = LoadEmailService(candidateEmail);
        var emailMatches = matches.Count(m => m.ContactType == Dispatcher.Email);
        if (emailService is null && emailMatches > 0)
            Log.Print($"[Orchestrator] ATENÇÃO: {emailMatches} de {matches.Count} matches são por e-mail e não serão enviados. Motivo: {emailUnavailable}");

        // Registrado ANTES de enfileirar: o dispatcher escreve o status neste mesmo objeto, que é o que
        // GET /api/v1/matches/{id} lê.
        var recorded = new ProcessResult { Status = "success", Matches = matches, DurationMs = clock.ElapsedMilliseconds };
        RecordMatch(recorded);

        var profile = LoadProfile(candidateId);
        var logged = new List<Match>();
        var queuedIds = new List<string>();
        foreach (var match in matches)
        {
            var (job, status) = BuildDispatchJob(match, emailService, emailUnavailable, candidatePhone, fileB64, profile);
            // Gravado antes do Enqueue: o envio pode concluir antes da linha seguinte rodar, e gravar depois
            // sobrescreveria o resultado real com "Enfileirado" para sempre.
            SetMatchStatus(match, status);
            if (job is not null)
            {
                try
                {
                    Dispatcher.Enqueue(job with { LogFile = logFile, OnResult = s => SetMatchStatus(match, s) });
                    queuedIds.Add(match.VacancyId);
                }
                catch (InvalidOperationException e)
                {
                    status = $"Erro ao enfileirar: {e.Message}";
                    SetMatchStatus(match, status);
                }
            }
            logged.Add(match with { Status = status });
        }

        if (candidateId != "")
        {
            try
            {
                _candidates.MarkApplied(candidateId, queuedIds);
            }
            catch (Exception e)
            {
                // Os envios já estão na fila: falhar a requisição aqui faria o usuário repeti-los.
                Log.Print($"[Orchestrator] Falha ao registrar candidaturas de {candidateId}: {e.Message}");
            }
        }

        ExecutionLog.Write(logFile, start, logged, vacancies);
        return recorded with { Matches = logged };
    }

    /// <summary>
    /// 0 = sem limite. Quem filtra aptidão é a LLM; cortar em N descartaria vagas com score praticamente
    /// idêntico ao das que passaram.
    /// </summary>
    private static int VacancyLimit()
    {
        var raw = AppConfig.EnvOrDefault("MATCH_VACANCY_LIMIT", "0");
        if (int.TryParse(raw, out var limit) && limit >= 0) return limit;
        Log.Print($"[Orchestrator] MATCH_VACANCY_LIMIT inválido (\"{raw}\"), usando 0 (sem limite)");
        return 0;
    }

    /// <summary>O cliente de e-mail do candidato, ou o motivo de não haver um.</summary>
    private (IEmailService? Service, string Unavailable) LoadEmailService(string candidateEmail)
    {
        if (candidateEmail == "") return (null, "Não disparado (campo 'candidate_email' ausente na requisição)");
        try
        {
            return (NewEmailService(_credentials.GetEmailCredentials(candidateEmail)), "");
        }
        catch (Exception e)
        {
            Log.Print($"[Orchestrator] Erro ao carregar credenciais para {candidateEmail}: {e.Message}");
            return (null, $"Não disparado (sem credenciais OAuth2 para {candidateEmail} — cadastre em POST /api/v1/credentials): {e.Message}");
        }
    }

    /// <summary>Sem perfil salvo (match manual) ou com falha ao ler, vale o texto padrão.</summary>
    private CandidateProfile? LoadProfile(string candidateId)
    {
        if (candidateId == "") return null;
        try
        {
            return _candidates.GetProfile(candidateId);
        }
        catch (Exception e)
        {
            Log.Print($"[Orchestrator] Falha ao carregar o perfil de {candidateId}, usando mensagem padrão: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Roda o match de cada perfil ativo com o currículo já guardado e devolve quantos rodaram. Falha de um
    /// perfil é logada e não interrompe os outros.
    /// </summary>
    public async Task<int> MatchStoredProfilesAsync(CancellationToken ct)
    {
        if (!_autoMatchLock.Wait(0, CancellationToken.None))
        {
            Log.Print("[Orchestrator] Match automático já em andamento, pulando esta rodada.");
            return 0;
        }
        try
        {
            var ran = 0;
            foreach (var profile in _candidates.ListProfiles().Where(p => p.Active))
            {
                Log.Print($"[Orchestrator] Match automático para o perfil {profile.Id}...");
                try
                {
                    await MatchResumeAsync(profile.ResumeB64, profile.ResumeMime, profile.Email, profile.Phone, ct);
                    ran++;
                }
                catch (Exception e)
                {
                    Log.Print($"[Orchestrator] Match automático falhou para {profile.Id}: {e.Message}");
                }
            }
            if (ran == 0) Log.Print("[Orchestrator] Nenhum perfil ativo com currículo salvo: match automático não rodou.");
            return ran;
        }
        finally
        {
            _autoMatchLock.Release();
        }
    }

    /// <summary>
    /// O job de envio do match e o status inicial dele. Job null quando o disparo nem chega a ser
    /// enfileirado: falta de credencial, de telefone ou canal desconhecido.
    /// </summary>
    private static (DispatchJob? Job, string Status) BuildDispatchJob(Match match, IEmailService? emailService,
        string emailUnavailable, string candidatePhone, string fileB64, CandidateProfile? profile)
    {
        var role = ApplicationMessage.SanitizeRole(match.Role);
        var job = new DispatchJob
        {
            Channel = match.ContactType,
            Target = match.ContactTarget,
            VacancyId = match.VacancyId,
            Body = ApplicationMessage.Body(profile, role, DateTimeOffset.Now),
            FileB64 = fileB64,
            Filename = "curriculo.pdf",
        };
        return match.ContactType switch
        {
            Dispatcher.Email when emailService is null => (null, emailUnavailable),
            Dispatcher.Email => (job with { EmailService = emailService, Subject = ApplicationMessage.Subject(role) }, Queued),
            Dispatcher.WhatsApp when candidatePhone == "" => (null, "Não disparado (telefone do candidato não fornecido)"),
            Dispatcher.WhatsApp => (job with { SenderPhone = candidatePhone }, Queued),
            _ => (null, $"Não disparado (tipo de contato desconhecido: '{match.ContactType}')"),
        };
    }

    private void SetMatchStatus(Match match, string status)
    {
        lock (_matches) match.Status = status;
    }
}
