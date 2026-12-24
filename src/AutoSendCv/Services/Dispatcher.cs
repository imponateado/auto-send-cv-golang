using System.Threading.Channels;
using AutoSendCv.Domain;

namespace AutoSendCv.Services;

/// <summary>Uma candidatura a ser enviada.</summary>
public record DispatchJob
{
    public string Channel { get; init; } = "";
    public string Target { get; init; } = "";
    public string VacancyId { get; init; } = "";
    public string SenderPhone { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Body { get; init; } = "";
    public string FileB64 { get; init; } = "";
    public string Filename { get; init; } = "";

    /// <summary>O arquivo de execução do match, onde o desfecho é anexado: o único registro que sobrevive a um restart.</summary>
    public string LogFile { get; init; } = "";

    /// <summary>
    /// O cliente OAuth do candidato, só para e-mail. Viaja no job porque o envio acontece muito depois da
    /// requisição que o criou.
    /// </summary>
    public IEmailService? EmailService { get; init; }

    /// <summary>Recebe o status final do envio.</summary>
    public Action<string>? OnResult { get; init; }
}

/// <summary>
/// Enfileira candidaturas por canal e as envia espaçadas no tempo. Uma fila por canal, drenadas em
/// paralelo: o limite a respeitar é por canal.
/// </summary>
// shortcut: a fila vive só em memória e um restart descarta os envios pendentes; criar uma tabela
// dispatch_queue com status e retry se isso começar a custar candidaturas.
public class Dispatcher
{
    public const string WhatsApp = "whatsapp";
    public const string Email = "email";

    /// <summary>Folgado de propósito: enfileirar não pode bloquear a requisição que acabou de fazer o match.</summary>
    private const int QueueCapacity = 256;

    /// <summary>Generoso porque inclui upload de mídia no WhatsApp e refresh de token no e-mail.</summary>
    private static readonly TimeSpan SendTimeout = TimeSpan.FromMinutes(2);

    private readonly Dictionary<string, Channel<DispatchJob>> _queues = [];
    private readonly List<Task> _workers = [];
    private readonly Func<DispatchJob, CancellationToken, Task> _send;
    private readonly Func<TimeSpan> _delay;

    /// <param name="send">Faz o envio de fato.</param>
    /// <param name="delay">Espaçamento entre envios; null usa o de produção.</param>
    public Dispatcher(Func<DispatchJob, CancellationToken, Task> send, Func<TimeSpan>? delay = null)
    {
        _send = send;
        _delay = delay ?? SendDelay;
        foreach (var name in new[] { WhatsApp, Email })
        {
            var queue = System.Threading.Channels.Channel.CreateBounded<DispatchJob>(QueueCapacity);
            _queues[name] = queue;
            _workers.Add(Task.Run(() => WorkAsync(name, queue.Reader)));
        }
    }

    /// <summary>
    /// 20 a 40 segundos entre dois envios do mesmo canal, para não parecer um robô disparando em rajada,
    /// que é o que o WhatsApp pune com banimento.
    /// </summary>
    internal static TimeSpan SendDelay() => TimeSpan.FromMilliseconds(Random.Shared.Next(20_000, 40_001));

    /// <summary>Põe o job na fila do canal, sem bloquear. Lança se o canal não existir ou a fila estiver cheia.</summary>
    public void Enqueue(DispatchJob job)
    {
        if (!_queues.TryGetValue(job.Channel, out var queue))
            throw new InvalidOperationException($"canal de envio desconhecido: \"{job.Channel}\"");
        if (!queue.Writer.TryWrite(job))
            throw new InvalidOperationException($"fila de {job.Channel} cheia ({QueueCapacity} itens), envio descartado");
    }

    /// <summary>Drena uma fila. O primeiro job sai na hora; o atraso vem antes de cada envio seguinte.</summary>
    private async Task WorkAsync(string channel, ChannelReader<DispatchJob> jobs)
    {
        var first = true;
        await foreach (var job in jobs.ReadAllAsync())
        {
            if (!first)
            {
                var wait = _delay();
                Log.Print($"[Dispatcher] Aguardando {wait.TotalSeconds:F0}s antes do próximo envio via {channel}...");
                await Task.Delay(wait);
            }
            first = false;

            string status;
            try
            {
                // Prazo próprio: o envio não pode morrer porque a requisição que o enfileirou já terminou.
                using var timeout = new CancellationTokenSource(SendTimeout);
                await _send(job, timeout.Token);
                status = "Sucesso (enviado)";
                Log.Print($"[Dispatcher] Enviado via {channel} para {job.Target} (vaga {job.VacancyId})");
            }
            catch (Exception e)
            {
                status = $"Erro no envio: {e.Message}";
                Log.Print($"[Dispatcher] Falha no envio via {channel} para {job.Target} (vaga {job.VacancyId}): {e.Message}");
            }

            ExecutionLog.AppendDispatchOutcome(job.LogFile, channel, job.Target, job.VacancyId, status);
            job.OnResult?.Invoke(status);
        }
    }

    /// <summary>Fecha as filas e espera drenarem.</summary>
    public Task StopAsync()
    {
        foreach (var queue in _queues.Values) queue.Writer.TryComplete();
        return Task.WhenAll(_workers);
    }
}
