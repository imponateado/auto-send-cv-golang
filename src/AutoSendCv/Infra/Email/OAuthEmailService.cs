using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AutoSendCv.Domain;
using AutoSendCv.Infra.Pdf;

namespace AutoSendCv.Infra.Email;

public class OAuthEmailService(EmailCredentials creds) : IEmailService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private const string DefaultAttachmentName = "curriculo.pdf";

    public async Task SendEmailAsync(string to, string subject, string body, string attachmentB64, string attachmentName, CancellationToken ct)
    {
        // O destino vem do texto de uma vaga, via LLM: uma quebra de linha injetaria cabeçalhos no e-mail.
        if (to.AsSpan().IndexOfAny('\r', '\n') >= 0) throw new ArgumentException("destinatário de e-mail inválido");
        if (attachmentName == "") attachmentName = DefaultAttachmentName;

        switch (creds.Provider.ToLowerInvariant())
        {
            case "google":
                await SendGoogleAsync(to, subject, body, attachmentB64, attachmentName, ct);
                break;
            case "microsoft":
                await SendMicrosoftAsync(to, subject, body, attachmentB64, attachmentName, ct);
                break;
            default:
                throw new NotSupportedException($"unsupported email oauth provider: {creds.Provider}");
        }
    }

    private async Task<string> RefreshTokenAsync(string tokenUrl, CancellationToken ct)
    {
        using var response = await Http.PostAsync(tokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = creds.ClientId,
            ["client_secret"] = creds.ClientSecret,
            ["refresh_token"] = creds.RefreshToken,
            ["grant_type"] = "refresh_token",
        }), ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"oauth token refresh failed: failed to refresh {creds.Provider} token, status: {(int)response.StatusCode}, body: {body}");
        return (string?)JsonNode.Parse(body)?["access_token"] ?? "";
    }

    private async Task SendGoogleAsync(string to, string subject, string body, string attachmentB64, string attachmentName, CancellationToken ct)
    {
        var token = await RefreshTokenAsync("https://oauth2.googleapis.com/token", ct);
        var raw = Encoding.UTF8.GetBytes(BuildRawRfc822(creds.Email, to, subject, body, attachmentB64, attachmentName));
        // base64url com padding, como a API do Gmail documenta.
        var encoded = Convert.ToBase64String(raw).Replace('+', '-').Replace('/', '_');
        await PostAsync("gmail api", "https://gmail.googleapis.com/gmail/v1/users/me/messages/send", token, new { raw = encoded }, ct);
    }

    private async Task SendMicrosoftAsync(string to, string subject, string body, string attachmentB64, string attachmentName, CancellationToken ct)
    {
        var token = await RefreshTokenAsync("https://login.microsoftonline.com/common/oauth2/v2.0/token", ct);
        await PostAsync("microsoft graph api", "https://graph.microsoft.com/v1.0/me/sendMail", token,
            BuildGraphPayload(to, subject, body, attachmentB64, attachmentName), ct);
    }

    internal static object BuildGraphPayload(string to, string subject, string body, string attachmentB64, string attachmentName) => new
    {
        message = new
        {
            subject,
            // O template é texto puro: escapar evita que um "<" do cargo ou do template quebre o HTML.
            body = new { contentType = "HTML", content = $"<p>{WebUtility.HtmlEncode(body).Replace("\n", "<br/>")}</p>" },
            toRecipients = new[] { new { emailAddress = new { address = to } } },
            attachments = attachmentB64 == "" ? [] : new[]
            {
                new Dictionary<string, string>
                {
                    ["@odata.type"] = "#microsoft.graph.fileAttachment",
                    ["name"] = attachmentName,
                    ["contentType"] = "application/pdf",
                    ["contentBytes"] = PdfExtractor.NormalizeBase64(attachmentB64),
                },
            },
        },
        saveToSentItems = "true",
    };

    private static async Task PostAsync(string api, string url, string token, object payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{api} returned status {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}");
    }

    /// <summary>
    /// A mensagem RFC 822 enviada pela API do Gmail. Assunto em RFC 2047 e corpo em base64, porque os dois
    /// vêm em português com acento e 7bit manglaria o texto.
    /// </summary>
    internal static string BuildRawRfc822(string from, string to, string subject, string body, string attachmentB64, string attachmentName)
    {
        const string boundary = "my-multipart-boundary-12345";
        var headers = $"From: {from}\r\nTo: {to}\r\nSubject: {EncodeHeader(subject)}\r\nMIME-Version: 1.0\r\n";
        var textPart = "Content-Type: text/plain; charset=UTF-8\r\nContent-Transfer-Encoding: base64\r\n\r\n"
            + Wrap(Convert.ToBase64String(Encoding.UTF8.GetBytes(body)));
        if (attachmentB64 == "") return headers + textPart;

        return headers
            + $"Content-Type: multipart/mixed; boundary={boundary}\r\n\r\n--{boundary}\r\n{textPart}\r\n--{boundary}\r\n"
            + $"Content-Type: application/pdf; name=\"{attachmentName}\"\r\n"
            + "Content-Transfer-Encoding: base64\r\n"
            + $"Content-Disposition: attachment; filename=\"{attachmentName}\"\r\n\r\n"
            + Wrap(PdfExtractor.NormalizeBase64(attachmentB64))
            + $"--{boundary}--\r\n";
    }

    /// <summary>RFC 2047 em base64. Cada encoded-word tem no máximo 75 caracteres e não parte um caractere ao meio.</summary>
    internal static string EncodeHeader(string text)
    {
        if (text.All(c => c is >= ' ' and <= '~')) return text;

        var words = new List<string>();
        var chunk = new List<byte>();
        foreach (var rune in text.EnumerateRunes())
        {
            var bytes = Encoding.UTF8.GetBytes(rune.ToString());
            if (chunk.Count + bytes.Length > 45)
            {
                words.Add(Word(chunk));
                chunk.Clear();
            }
            chunk.AddRange(bytes);
        }
        words.Add(Word(chunk));
        return string.Join("\r\n ", words);

        static string Word(List<byte> bytes) => $"=?UTF-8?B?{Convert.ToBase64String([.. bytes])}?=";
    }

    /// <summary>Linhas de 76 caracteres terminadas em CRLF, como o RFC 2045 exige de corpos base64.</summary>
    private static string Wrap(string base64) =>
        string.Concat(base64.Chunk(76).Select(line => new string(line) + "\r\n"));
}
