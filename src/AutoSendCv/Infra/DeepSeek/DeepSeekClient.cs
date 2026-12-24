using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSendCv.Domain;
using AutoSendCv.Infra.Pdf;
using AutoSendCv.Prompt;

namespace AutoSendCv.Infra.DeepSeek;

public class DeepSeekClient(string apiKey, string model, string apiUrl = "https://api.deepseek.com") : ILlmService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private readonly string _model = model != "" ? model : "deepseek-flash";

    public async Task<MatchResult> MatchResumeAsync(string fileB64, string fileMime, IReadOnlyList<string> vacancies, CancellationToken ct)
    {
        // ExtractTextAsync e não o parser direto: currículo em PDF só com imagem precisa do OCR, senão o
        // prompt vai sem currículo e a resposta é sempre zero matches.
        var resume = await ExtractTextAsync(fileB64, fileMime, ct);
        if (string.IsNullOrWhiteSpace(resume)) throw new InvalidDataException("currículo sem texto legível");

        // A persona e o critério estão no MatchPrompt.MD; o system prompt só garante a resposta em JSON.
        var text = await ChatAsync(new
        {
            model = _model,
            messages = new[]
            {
                new { role = "system", content = "Você responde apenas com o JSON estruturado solicitado." },
                new { role = "user", content = MatchPrompt.BuildMatch(resume, vacancies) },
            },
            response_format = new { type = "json_object" },
        }, ct);
        Log.Print($"[DeepSeekClient] Raw response content from model:\n{text}");
        return JsonSerializer.Deserialize<MatchResult>(text, Json.Options)
            ?? throw new JsonException("failed to parse structured result from deepseek response text");
    }

    public Task<List<float[]>> GetEmbeddingsAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        throw new NotSupportedException("deepseek does not support embeddings. Please configure Ollama as the embedding provider");

    /// <summary>
    /// Imagem vai para o OCR com visão; PDF e texto puro ficam no parser local, exceto PDF sem camada de
    /// texto, cujas imagens vão para o OCR (a API não aceita PDF).
    /// </summary>
    public async Task<string> ExtractTextAsync(string fileB64, string fileMime, CancellationToken ct)
    {
        if (fileMime.StartsWith("image/")) return await OcrImageAsync(fileB64, fileMime, Ocr.VacancyPrompt, ct);

        var text = PdfExtractor.ExtractTextFromBase64(fileB64, fileMime);
        if (!string.IsNullOrWhiteSpace(text) || !fileMime.Contains("pdf")) return text;

        Log.Print("[DeepSeekClient] PDF sem texto extraível, recorrendo ao OCR das imagens...");
        var pages = new List<string>();
        foreach (var png in PdfExtractor.PageImages(fileB64))
            pages.Add(await OcrImageAsync(png, "image/png", Ocr.ResumePrompt, ct));
        text = string.Join('\n', pages).Trim();
        return text != "" ? text : throw new InvalidDataException("OCR do PDF não retornou texto");
    }

    private async Task<string> OcrImageAsync(string fileB64, string fileMime, string prompt, CancellationToken ct)
    {
        var text = await ChatAsync(new
        {
            model = _model,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new { url = $"data:{fileMime};base64,{PdfExtractor.NormalizeBase64(fileB64)}", detail = "high" } },
                    },
                },
            },
        }, ct);
        text = text.Trim();
        Log.Print($"[DeepSeekClient] OCR: {text.Length} caracteres transcritos.");
        return text;
    }

    /// <summary>Manda o pedido ao chat completions e devolve o conteúdo da primeira resposta.</summary>
    private async Task<string> ChatAsync(object payload, CancellationToken ct)
    {
        if (apiKey == "") throw new InvalidOperationException("deepseek client is misconfigured: api key is required");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{apiUrl}/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = JsonContent.Create(payload);

        Log.Print($"[DeepSeekClient] Enviando pedido para {request.RequestUri} (model: {_model})...");
        using var response = await Http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Log.Print($"[DeepSeekClient] Resposta recebida. Status: {(int)response.StatusCode}");
        if ((int)response.StatusCode != 200)
        {
            Log.Print($"[DeepSeekClient] Error response body: {body}");
            throw new LlmStatusException("deepseek", (int)response.StatusCode, body);
        }

        var content = (string?)JsonNode.Parse(body)?["choices"]?.AsArray().FirstOrDefault()?["message"]?["content"];
        return !string.IsNullOrEmpty(content) ? content : throw new InvalidDataException("deepseek returned an empty response");
    }
}
