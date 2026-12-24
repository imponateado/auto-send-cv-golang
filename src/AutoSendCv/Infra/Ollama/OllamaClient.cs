using System.Text.Json;
using AutoSendCv.Domain;
using AutoSendCv.Infra.Pdf;

namespace AutoSendCv.Infra.Ollama;

/// <summary>Gera embeddings numa instância local do Ollama.</summary>
public class OllamaClient(string apiUrl, string model) : ILlmService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private readonly string _apiUrl = apiUrl != "" ? apiUrl : "http://localhost:11434";
    private readonly string _model = model != "" ? model : "nomic-embed-text";

    private record EmbedResponse(List<float[]> Embeddings);

    public Task<MatchResult> MatchResumeAsync(string fileB64, string fileMime, IReadOnlyList<string> vacancies, CancellationToken ct) =>
        throw new NotSupportedException("ollama client does not support matching resumes (only Gemini/DeepSeek LLM services are supported for matching)");

    public async Task<List<float[]>> GetEmbeddingsAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (texts.Count == 0) return [];

        Log.Print($"[OllamaClient] Generating embeddings for {texts.Count} text items using model {_model}...");
        HttpResponseMessage response;
        try
        {
            response = await Http.PostAsJsonAsync($"{_apiUrl}/api/embed", new { model = _model, input = texts }, ct);
        }
        catch (HttpRequestException e)
        {
            throw new HttpRequestException($"http request to ollama embeddings failed: {e.Message}. Is Ollama running?", e);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if ((int)response.StatusCode != 200)
                throw new HttpRequestException($"ollama embedding api returned status code {(int)response.StatusCode}: {body}");
            return JsonSerializer.Deserialize<EmbedResponse>(body, Json.Options)?.Embeddings ?? [];
        }
    }

    public Task<string> ExtractTextAsync(string fileB64, string fileMime, CancellationToken ct) =>
        fileMime.StartsWith("image/")
            ? throw new NotSupportedException($"ollama não suporta OCR de imagem ({fileMime})")
            : Task.FromResult(PdfExtractor.ExtractTextFromBase64(fileB64, fileMime));
}
