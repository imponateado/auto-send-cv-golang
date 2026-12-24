using AutoSendCv.Domain;

namespace AutoSendCv.Infra.MultiLlm;

/// <summary>Tenta o primário (até 3 vezes) e, se esgotar, o secundário (até 3 vezes), quando há um.</summary>
public class FallbackLlmService(ILlmService primary, ILlmService? secondary) : ILlmService
{
    private const int MaxAttempts = 3;

    /// <summary>A espera antes da tentativa n+1 (trocável para o teste não dormir).</summary>
    internal Func<int, TimeSpan> Backoff { get; init; } =
        attempt => TimeSpan.FromSeconds(attempt) + TimeSpan.FromMilliseconds(Random.Shared.Next(300));

    public Task<MatchResult> MatchResumeAsync(string fileB64, string fileMime, IReadOnlyList<string> vacancies, CancellationToken ct) =>
        TryAsync("matching", llm => llm.MatchResumeAsync(fileB64, fileMime, vacancies, ct), ct);

    public Task<List<float[]>> GetEmbeddingsAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        TryAsync("embeddings", llm => llm.GetEmbeddingsAsync(texts, ct), ct);

    public Task<string> ExtractTextAsync(string fileB64, string fileMime, CancellationToken ct) =>
        TryAsync("text extraction", llm => llm.ExtractTextAsync(fileB64, fileMime, ct), ct);

    /// <summary>Só erro que pode passar sozinho. Em 429 (cota) e timeout, se há outro provedor, vai direto para ele:
    /// três timeouts seguidos consumiriam o prazo do match inteiro.</summary>
    private static bool Retryable(Exception e, bool hasNext) => e switch
    {
        LlmStatusException { Code: 429 } => !hasNext,
        LlmStatusException s => s.Code >= 500,
        TaskCanceledException => !hasNext, // timeout do HttpClient
        _ => true, // rede
    };

    /// <summary>Devolve o erro do último provedor tentado.</summary>
    private async Task<T> TryAsync<T>(string op, Func<ILlmService, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await WithRetryAsync("primary " + op, () => call(primary), secondary is not null, ct);
        }
        catch (Exception e) when (secondary is not null && !ct.IsCancellationRequested)
        {
            Log.Print($"[FallbackLLM] Primary {op} failed: {e.Message}. Falling back to secondary provider...");
            return await WithRetryAsync("secondary " + op, () => call(secondary), false, ct);
        }
    }

    private async Task<T> WithRetryAsync<T>(string name, Func<Task<T>> call, bool hasNext, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.Print($"[FallbackLLM] {name} tentativa {attempt}/{MaxAttempts} falhou: {e.Message}");
                if (attempt == MaxAttempts || !Retryable(e, hasNext)) throw;
            }
            await Task.Delay(Backoff(attempt), ct);
        }
    }
}
