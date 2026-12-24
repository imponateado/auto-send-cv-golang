using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSendCv.Domain;
using AutoSendCv.Infra.Pdf;
using AutoSendCv.Prompt;

namespace AutoSendCv.Infra.Gemini;

public class GeminiClient(string apiKey, string model, string? apiUrl = null) : ILlmService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private readonly string _model = model != "" ? model : "gemini-3.8-flash";
    private readonly string _apiUrl = apiUrl ?? "https://generativelanguage.googleapis.com/v1beta";

    private static readonly object MatchSchema = new
    {
        type = "OBJECT",
        required = new[] { "matches" },
        properties = new
        {
            matches = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    required = new[] { "index", "role", "reason", "contact_type", "contact_target" },
                    properties = new
                    {
                        index = new { type = "INTEGER", description = "Índice numérico da vaga que deu match na lista recebida (iniciando em 0)" },
                        role = new { type = "STRING", description = "Cargo da vaga, copiado do anúncio, sem inventar nem reescrever (ex: \"Desenvolvedor Backend Java\"). Vai literalmente na mensagem enviada ao recrutador. Se o anúncio não disser o cargo, retornar string vazia" },
                        reason = new { type = "STRING", description = "Explicação em português de por que o currículo do candidato bate com os requisitos da vaga" },
                        contact_type = new { type = "STRING", @enum = new[] { "email", "whatsapp" }, description = "Meio de contato identificado na vaga para se candidatar" },
                        contact_target = new { type = "STRING", description = "O e-mail ou o número de telefone da empresa informado na vaga. Se for telefone (contact_type 'whatsapp'), retornar somente dígitos com o código do país 55 antes do DDD (ex: 5561992055310)" },
                    },
                },
            },
        },
    };

    public async Task<MatchResult> MatchResumeAsync(string fileB64, string fileMime, IReadOnlyList<string> vacancies, CancellationToken ct)
    {
        // O currículo vai como anexo inline (o Gemini lê o PDF com layout), então {curriculo} só aponta para ele.
        var text = await GenerateAsync(fileB64, fileMime, MatchPrompt.BuildMatch(MatchPrompt.ResumeAttached, vacancies),
            new { responseMimeType = "application/json", responseSchema = MatchSchema }, ct);
        Log.Print($"[GeminiClient] Raw response content from model:\n{text}");
        return JsonSerializer.Deserialize<MatchResult>(text, Json.Options)
            ?? throw new JsonException("failed to parse structured result from gemini response text");
    }

    public Task<List<float[]>> GetEmbeddingsAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        throw new NotSupportedException("gemini embedding is deprecated in this project. Please configure Ollama as the embedding provider");

    /// <summary>
    /// Imagem vai para o OCR multimodal; PDF e texto puro ficam no parser local, que não custa chamada de
    /// API, exceto PDF sem camada de texto (currículo exportado como imagem), que vai inteiro para o OCR.
    /// </summary>
    public async Task<string> ExtractTextAsync(string fileB64, string fileMime, CancellationToken ct)
    {
        if (fileMime.StartsWith("image/")) return await OcrAsync(fileB64, fileMime, Ocr.VacancyPrompt, ct);

        var text = PdfExtractor.ExtractTextFromBase64(fileB64, fileMime);
        if (!string.IsNullOrWhiteSpace(text) || !fileMime.Contains("pdf")) return text;

        Log.Print("[GeminiClient] PDF sem texto extraível, recorrendo ao OCR...");
        text = await OcrAsync(fileB64, "application/pdf", Ocr.ResumePrompt, ct);
        // Erro em vez de texto vazio: o fallback tenta o outro provedor e o matching não segue com
        // currículo em branco.
        return text != "" ? text : throw new InvalidDataException("OCR do PDF não retornou texto");
    }

    private async Task<string> OcrAsync(string fileB64, string fileMime, string prompt, CancellationToken ct)
    {
        var text = (await GenerateAsync(fileB64, fileMime, prompt, null, ct)).Trim();
        Log.Print($"[GeminiClient] OCR: {text.Length} caracteres transcritos.");
        return text;
    }

    /// <summary>Manda o arquivo e o prompt ao generateContent e devolve o texto da resposta.</summary>
    private async Task<string> GenerateAsync(string fileB64, string fileMime, string prompt, object? generationConfig, CancellationToken ct)
    {
        if (apiKey == "") throw new InvalidOperationException("gemini client is misconfigured: api key is required");

        var payload = new Dictionary<string, object>
        {
            ["contents"] = new[]
            {
                new
                {
                    parts = new object[]
                    {
                        new { inlineData = new { mimeType = fileMime != "" ? fileMime : "application/pdf", data = PdfExtractor.NormalizeBase64(fileB64) } },
                        new { text = prompt },
                    },
                },
            },
        };
        if (generationConfig is not null) payload["generationConfig"] = generationConfig;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_apiUrl}/models/{_model}:generateContent");
        request.Headers.Add("x-goog-api-key", apiKey);
        request.Content = JsonContent.Create(payload);

        Log.Print($"[GeminiClient] Enviando {fileMime} para {request.RequestUri}...");
        using var response = await Http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Log.Print($"[GeminiClient] Resposta recebida. Status: {(int)response.StatusCode}");
        if ((int)response.StatusCode != 200)
        {
            Log.Print($"[GeminiClient] Error response body: {body}");
            throw new LlmStatusException("gemini", (int)response.StatusCode, body);
        }

        // Sem candidates/parts é resposta vazia (ex.: bloqueio de segurança); parte sem "text" vale "".
        var parts = JsonNode.Parse(body)?["candidates"]?.AsArray().FirstOrDefault()?["content"]?["parts"]?.AsArray();
        return parts is { Count: > 0 } ? (string?)parts[0]?["text"] ?? "" : throw new InvalidDataException("gemini returned an empty response");
    }
}
