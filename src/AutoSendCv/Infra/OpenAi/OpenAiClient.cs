using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSendCv.Domain;
using AutoSendCv.Infra.Pdf;
using AutoSendCv.Prompt;

namespace AutoSendCv.Infra.OpenAi;

/// <summary>Host é a URL base, até antes de /chat/completions. VisionModel vazio usa Model; Temperature null não é enviada.</summary>
public record OpenAiOptions(string Host, string Model, string Key = "", string VisionModel = "", double? Temperature = null, int TimeoutSeconds = 120);

/// <summary>Qualquer API compatível com o chat completions da OpenAI.</summary>
public class OpenAiClient(OpenAiOptions options) : ILlmService
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds) };

    public async Task<MatchResult> MatchResumeAsync(string fileB64, string fileMime, IReadOnlyList<string> vacancies, CancellationToken ct)
    {
        // ExtractTextAsync e não o parser direto: currículo em PDF só com imagem precisa do OCR, senão o
        // prompt vai sem currículo e a resposta é sempre zero matches.
        var resume = await ExtractTextAsync(fileB64, fileMime, ct);
        if (string.IsNullOrWhiteSpace(resume)) throw new InvalidDataException("currículo sem texto legível");

        // A persona e o critério estão no MatchPrompt.MD; o system prompt só garante a resposta em JSON.
        var text = await ChatAsync(options.Model, new()
        {
            ["messages"] = new[]
            {
                new { role = "system", content = "Você responde apenas com o JSON estruturado solicitado." },
                new { role = "user", content = MatchPrompt.BuildMatch(resume, vacancies) },
            },
            ["response_format"] = new { type = "json_object" },
        }, ct);
        Log.Print($"[OpenAiClient] Raw response content from model:\n{text}");
        // Alguns modelos embrulham o JSON em ```json ou escrevem algo em volta.
        var (start, end) = (text.IndexOf('{'), text.LastIndexOf('}'));
        if (start < 0 || end < start) throw new JsonException("a resposta da LLM não contém um objeto JSON");
        return JsonSerializer.Deserialize<MatchResult>(text[start..(end + 1)], Json.Options)!;
    }

    public Task<List<float[]>> GetEmbeddingsAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        throw new NotSupportedException("os embeddings vêm do Ollama, não da API de chat");

    /// <summary>
    /// Imagem vai para o OCR com visão; PDF e texto puro ficam no parser local, exceto PDF sem camada de
    /// texto, cujas imagens vão para o OCR (receber PDF não é padrão entre as APIs compatíveis).
    /// </summary>
    public async Task<string> ExtractTextAsync(string fileB64, string fileMime, CancellationToken ct)
    {
        if (fileMime.StartsWith("image/")) return await OcrImageAsync(fileB64, fileMime, Ocr.VacancyPrompt, ct);

        var text = PdfExtractor.ExtractTextFromBase64(fileB64, fileMime);
        if (!string.IsNullOrWhiteSpace(text) || !fileMime.Contains("pdf")) return text;

        Log.Print("[OpenAiClient] PDF sem texto extraível, recorrendo ao OCR das imagens...");
        var pages = new List<string>();
        foreach (var (image, mime) in PdfExtractor.PageImages(fileB64))
            pages.Add(await OcrImageAsync(image, mime, Ocr.ResumePrompt, ct));
        text = string.Join('\n', pages).Trim();
        return text != "" ? text : throw new InvalidDataException("OCR do PDF não retornou texto");
    }

    private async Task<string> OcrImageAsync(string fileB64, string fileMime, string prompt, CancellationToken ct)
    {
        var text = await ChatAsync(options.VisionModel != "" ? options.VisionModel : options.Model, new()
        {
            ["messages"] = new[]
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
        Log.Print($"[OpenAiClient] OCR: {text.Length} caracteres transcritos.");
        return text;
    }

    /// <summary>Manda o pedido ao chat completions e devolve o conteúdo da primeira resposta.</summary>
    private async Task<string> ChatAsync(string model, Dictionary<string, object> payload, CancellationToken ct)
    {
        if (options.Host == "" || model == "")
            throw new InvalidOperationException("LLM não configurada: preencha OPENAI_API_HOST e OPENAI_API_MODEL no .env");

        payload["model"] = model;
        if (options.Temperature is { } temperature) payload["temperature"] = temperature;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{options.Host.TrimEnd('/')}/chat/completions");
        // Servidor local (LM Studio, llama.cpp, Ollama) costuma não ter chave.
        if (options.Key != "") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Key);
        request.Content = JsonContent.Create(payload);

        Log.Print($"[OpenAiClient] Enviando pedido para {request.RequestUri} (model: {model})...");
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Log.Print($"[OpenAiClient] Resposta recebida. Status: {(int)response.StatusCode}");
        if ((int)response.StatusCode != 200)
        {
            Log.Print($"[OpenAiClient] Error response body: {body}");
            throw new LlmStatusException(request.RequestUri!.Host, (int)response.StatusCode, body);
        }

        var content = (string?)JsonNode.Parse(body)?["choices"]?.AsArray().FirstOrDefault()?["message"]?["content"];
        return !string.IsNullOrEmpty(content) ? content : throw new InvalidDataException("a LLM devolveu uma resposta vazia");
    }
}
