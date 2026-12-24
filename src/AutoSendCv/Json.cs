using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutoSendCv;

public static class Json
{
    /// <summary>O contrato da API e das respostas das LLMs: snake_case, acento sem escape.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
