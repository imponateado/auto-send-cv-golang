using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoSendCv.Domain;
using AutoSendCv.Infra.Email;

namespace AutoSendCv.Tests;

public class EmailTests
{
    private static string Decode(string base64) => Encoding.UTF8.GetString(Convert.FromBase64String(base64.Replace("\r\n", "")));

    [Fact]
    public void Rfc822_preserves_accents_and_attachment()
    {
        var body = string.Concat(Enumerable.Repeat("Motivo: experiência sólida em manutenção e automação. ", 5));
        var raw = OAuthEmailService.BuildRawRfc822("de@x.com", "para@y.com", "Candidatura - Processamento Automático", body, "data:x;base64,aGVs\nbG8=", "curriculo.pdf");

        Assert.All(raw, c => Assert.True(c < 128));
        Assert.All(raw.Split("\r\n"), line => Assert.True(line.Length <= 78));
        var parts = raw.Split("--my-multipart-boundary-12345");
        Assert.Equal(4, parts.Length);
        Assert.StartsWith("From: de@x.com\r\nTo: para@y.com\r\nSubject: =?UTF-8?B?", parts[0]);
        Assert.Equal(body, Decode(parts[1].Split("\r\n\r\n")[1]));
        Assert.Contains("filename=\"curriculo.pdf\"", parts[2]);
        Assert.Equal("hello", Decode(parts[2].Split("\r\n\r\n")[1]));
        Assert.Equal("--\r\n", parts[3]);
    }

    [Fact]
    public void Header_encoding_splits_long_text_without_breaking_characters()
    {
        Assert.Equal("Candidatura", OAuthEmailService.EncodeHeader("Candidatura"));

        var subject = "Candidatura - " + string.Concat(Enumerable.Repeat("çã🚀", 20));
        var words = OAuthEmailService.EncodeHeader(subject).Split("\r\n ");
        Assert.All(words, w => Assert.True(w.Length <= 75));
        var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
        Assert.Equal(subject, string.Concat(words.Select(w => strict.GetString(Convert.FromBase64String(Regex.Match(w, @"^=\?UTF-8\?B\?(.+)\?=$").Groups[1].Value)))));
    }

    [Fact]
    public void Graph_payload_escapes_html_and_has_the_attachment()
    {
        var json = JsonSerializer.SerializeToNode(OAuthEmailService.BuildGraphPayload("rh@y.com", "Oi", "linha <1>\nlinha 2", "aGVsbG8=", "cv.pdf"))!["message"]!;
        Assert.Equal("<p>linha &lt;1&gt;<br/>linha 2</p>", (string?)json["body"]!["content"]);
        Assert.Equal("rh@y.com", (string?)json["toRecipients"]![0]!["emailAddress"]!["address"]);
        Assert.Equal("#microsoft.graph.fileAttachment", (string?)json["attachments"]![0]!["@odata.type"]);
    }

    // O destino sai do texto de uma vaga: uma quebra de linha viraria um cabeçalho Bcc.
    [Fact]
    public Task Rejects_header_injection_in_the_recipient() => Assert.ThrowsAsync<ArgumentException>(() =>
        new OAuthEmailService(new EmailCredentials("a@x.com", "google", "", "", "")).SendEmailAsync("rh@y.com\r\nBcc: x@z.com", "", "", "", "", default));
}
