using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AutoSendCv.Config;
using AutoSendCv.Domain;
using AutoSendCv.Infra.WhatsApp;

namespace AutoSendCv.Services;

public record FlushStatus(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastRun,
    int LastCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastError,
    int PendingCount);

/// <summary>Acumula as mensagens dos grupos observados e, após um tempo de silêncio, as transforma em vagas.</summary>
public partial class GroupWatcher
{
    private static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Uma rodada inteira de match automático: extração, embeddings, LLM e o enfileiramento dos disparos (não
    /// a drenagem da fila).
    /// </summary>
    private static readonly TimeSpan AutoMatchTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Espaça as chamadas de OCR: há plano gratuito limitado a 10 requisições por minuto. Ninguém espera por
    /// este caminho, então minutos aqui não custam nada.
    /// </summary>
    private static readonly TimeSpan OcrMinInterval = TimeSpan.FromSeconds(6);

    private readonly IGroupWatchRepository _repo;
    private readonly WhatsAppManager _whatsApp;
    private readonly IOrchestrator _orchestrator;
    private readonly ILlmService? _llm;

    // shortcut: buffer só em memória, um restart dentro da janela de debounce descarta a rajada; persistir na
    // chegada se isso começar a perder vagas.
    private readonly List<BufferedMessage> _pending = [];
    private readonly Timer _debounce;
    private readonly SemaphoreSlim _flushLock = new(1, 1);

    // shortcut: só em memória, então um restart faz o próximo flush do dia limpar as vagas de novo; derivar de
    // MAX(processed_at) se houver mais de uma rajada por dia.
    private DateTime _lastFlushDay;
    private volatile FlushStatus _lastRun = new(null, 0, null, 0);

    internal TimeSpan DebounceDelay { get; set; } = DebounceDelayFromEnv();

    public GroupWatcher(IGroupWatchRepository repo, WhatsAppManager whatsApp, IOrchestrator orchestrator, ILlmService? llm)
    {
        (_repo, _whatsApp, _orchestrator, _llm) = (repo, whatsApp, orchestrator, llm);
        _debounce = new Timer(_ => _ = FlushFromTimerAsync());
        Log.Print($"[GroupWatcher] Flush automático após {DebounceDelay} de silêncio no grupo.");
    }

    [GeneratedRegex(@"^(?:(\d+(?:\.\d+)?)(ms|h|m|s))+$")]
    private static partial Regex DurationRegex();

    /// <summary>Lê uma duração no formato do Go ("10m", "30s", "1h30m"). Null se inválida ou zero.</summary>
    internal static TimeSpan? ParseDuration(string raw)
    {
        var match = DurationRegex().Match(raw);
        if (!match.Success) return null;
        var total = match.Groups[1].Captures.Zip(match.Groups[2].Captures, (number, unit) =>
            double.Parse(number.Value, CultureInfo.InvariantCulture) * unit.Value switch { "h" => 3_600_000, "m" => 60_000, "s" => 1000, _ => 1 }).Sum();
        // O teto é o do Timer (~49 dias): acima dele a exceção só apareceria na primeira mensagem.
        return total is >= 1 and < uint.MaxValue - 1 ? TimeSpan.FromMilliseconds(total) : null;
    }

    /// <summary>Um typo na variável não pode virar um watcher que nunca dispara: cai no padrão, logando.</summary>
    private static TimeSpan DebounceDelayFromEnv()
    {
        var raw = AppConfig.EnvOrDefault("GROUP_FLUSH_DEBOUNCE", "");
        if (raw == "") return DefaultDebounceDelay;
        if (ParseDuration(raw) is { } delay) return delay;
        Log.Print($"[GroupWatcher] GROUP_FLUSH_DEBOUNCE inválido (\"{raw}\"), usando o default de {DefaultDebounceDelay}");
        return DefaultDebounceDelay;
    }

    public Task<List<GroupInfo>> ListJoinedGroupsAsync(string phone, CancellationToken ct) => _whatsApp.ListJoinedGroupsAsync(phone, ct);

    public List<WatchedGroup> GetWatchedGroups(string phone) => _repo.ListWatchedGroups(phone);

    public List<string> ListWatchedPhones() => _repo.ListAllWatchedPhones();

    /// <summary>Persiste os grupos observados do número e atualiza o listener ao vivo.</summary>
    public Task SetWatchedGroupsAsync(string phone, IReadOnlyList<GroupInfo> groups, CancellationToken ct)
    {
        _repo.SetWatchedGroups(phone, groups);
        return _whatsApp.WatchGroupsAsync(phone, groups.Select(g => g.Jid), OnMessage, ct);
    }

    /// <summary>
    /// Acumula a mensagem e reinicia o debounce. Não toca no disco: roda no laço de eventos do WhatsApp.
    /// Mensagem reentregue é ignorada e não adia o flush.
    /// </summary>
    internal void OnMessage(BufferedMessage message)
    {
        lock (_pending)
        {
            if (_pending.Any(m => m.Phone == message.Phone && m.MessageId == message.MessageId)) return;
            _pending.Add(message);
        }
        _debounce.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
    }

    private async Task FlushFromTimerAsync()
    {
        try
        {
            await FlushNowAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            Log.Print($"[GroupWatcher] debounced flush failed: {e.Message}");
        }
    }

    /// <summary>
    /// Indexa as mensagens do buffer como vagas e só então as arquiva. Se falhar, elas continuam no buffer
    /// para a próxima tentativa. Devolve quantas vagas foram salvas.
    /// </summary>
    public async Task<int> FlushNowAsync(CancellationToken ct)
    {
        await _flushLock.WaitAsync(ct);
        try
        {
            var count = await FlushPendingAsync(ct);
            RecordRun(count, null);
            return count;
        }
        catch (Exception e)
        {
            RecordRun(0, e.Message);
            throw;
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private async Task<int> FlushPendingAsync(CancellationToken ct)
    {
        BufferedMessage[] messages;
        lock (_pending) messages = [.. _pending];
        if (messages.Length == 0) return 0;

        await OcrPendingAsync(messages, ct);

        // Vagas valem por um dia: o primeiro flush de cada dia começa do zero.
        if (_lastFlushDay != DateTime.Today)
        {
            _orchestrator.ClearVacancies();
            _lastFlushDay = DateTime.Today;
        }

        var count = await _orchestrator.PopulateVacancyTextsAsync([.. messages.Select(m => m.Text)], ct);

        try
        {
            _repo.ArchiveMessages(messages);
        }
        catch (Exception e)
        {
            // Perde proveniência, não vaga: melhor seguir do que reprocessar tudo no próximo flush.
            Log.Print($"[GroupWatcher] failed to archive {messages.Length} processed messages: {e.Message}");
        }

        // Só o prefixo processado: o que chegou durante o flush fica para a próxima rodada.
        lock (_pending) _pending.RemoveRange(0, messages.Length);

        if (count > 0) _ = AutoMatchAsync();
        return count;
    }

    private async Task AutoMatchAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(AutoMatchTimeout);
            await _orchestrator.MatchStoredProfilesAsync(timeout.Token);
        }
        catch (Exception e)
        {
            Log.Print($"[GroupWatcher] match automático falhou: {e.Message}");
        }
    }

    /// <summary>
    /// Transcreve as imagens e junta o texto à legenda, trocando os itens de messages, para o arquivamento
    /// guardar exatamente o texto que virou vaga. Falha de uma imagem não interrompe o flush.
    /// </summary>
    private async Task OcrPendingAsync(BufferedMessage[] messages, CancellationToken ct)
    {
        if (_llm is null) return;

        var first = true;
        for (var i = 0; i < messages.Length; i++)
        {
            if (messages[i].Image is not { Length: > 0 } image) continue;
            if (!first) await Task.Delay(OcrMinInterval, ct);
            first = false;

            try
            {
                var text = await _llm.ExtractTextAsync(Convert.ToBase64String(image), messages[i].ImageMime, ct);
                messages[i] = messages[i] with { Text = $"{messages[i].Text}\n{text}".Trim() };
            }
            // Cancelado não é imagem ilegível: seguir arquivaria as restantes sem o texto delas.
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.Print($"[GroupWatcher] OCR falhou na mensagem {messages[i].MessageId}: {e.Message}");
            }
        }
    }

    private void RecordRun(int count, string? error) => _lastRun = new FlushStatus(DateTimeOffset.Now, count, error, 0);

    /// <summary>Quantas mensagens estão no buffer e o resultado do último flush.</summary>
    public FlushStatus Status()
    {
        lock (_pending) return _lastRun with { PendingCount = _pending.Count };
    }

    /// <summary>Reinstala os listeners de todo número com grupo observado. Falha de um número só é logada.</summary>
    public async Task BootstrapAsync(CancellationToken ct)
    {
        foreach (var phone in _repo.ListAllWatchedPhones())
        {
            try
            {
                await _whatsApp.WatchGroupsAsync(phone, _repo.ListWatchedGroups(phone).Select(g => g.GroupJid), OnMessage, ct);
            }
            catch (Exception e)
            {
                Log.Print($"[GroupWatcher] failed to watch groups for {phone}: {e.Message}");
            }
        }
    }
}
