using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSendCv.Domain;
using AutoSendCv.Infra.WhatsApp;

namespace AutoSendCv.Tests;

public class WhatsAppTests
{
    private const string LoggedIn = """{"phone":"55","jid":"55:1@s.whatsapp.net","tracked":true,"connected":true,"logged_in":true}""";
    private const string Blank = """{"phone":"55","tracked":true,"connected":false,"logged_in":false}""";

    private readonly List<JsonNode> _calls = [];

    /// <summary>Manager sobre uma ponte falsa, que responde por método.</summary>
    private WhatsAppManager Create(Func<string, JsonNode, string> reply) => new((request, _) =>
    {
        var node = JsonSerializer.SerializeToNode(request, Json.Options)!;
        lock (_calls) _calls.Add(node);
        return Task.FromResult(JsonDocument.Parse(reply((string)node["method"]!, node)).RootElement);
    })
    { TypingDuration = () => TimeSpan.Zero };

    private IEnumerable<string> Methods => _calls.Select(c => (string)c["method"]!);

    private static JsonElement Event(object e) => JsonSerializer.SerializeToElement(e);

    [Theory]
    [InlineData("5561992055310@s.whatsapp.net", "5561992055310@s.whatsapp.net")]
    [InlineData("184095216803890@lid", "184095216803890@lid")]
    [InlineData("(61) 99205-5310", "5561992055310@s.whatsapp.net")]
    [InlineData("61992055310", "5561992055310@s.whatsapp.net")]
    [InlineData("5561992055310", "5561992055310@s.whatsapp.net")]
    public void Recipient_jid(string to, string want) => Assert.Equal(want, WhatsAppManager.BuildRecipientJid(to));

    [Fact]
    public void Extracts_the_first_text_present()
    {
        Assert.Equal("", WhatsAppManager.ExtractText("", "", "", ""));
        Assert.Equal("vaga em print", WhatsAppManager.ExtractText("", "vaga em print", "", ""));
        Assert.Equal("vaga com link", WhatsAppManager.ExtractText("", "", "", "vaga com link"));
    }

    [Fact]
    public async Task Sends_to_the_resolved_jid_after_typing()
    {
        var manager = Create((method, _) => method switch
        {
            "ensure" => LoggedIn,
            "is_on_whatsapp" => """{"is_in":true,"jid":"556192055310@s.whatsapp.net"}""",
            "upload" => "\"ZG9j\"",
            _ => "null",
        });
        await manager.SendDocumentAsync("55", "(61) 99205-5310", "legenda", "hello"u8.ToArray(), "curriculo.pdf", default);

        Assert.Equal(["ensure", "is_on_whatsapp", "upload", "chat_presence", "chat_presence", "send_document"], Methods);
        Assert.Equal("5561992055310", (string?)_calls[1]["to"]);
        Assert.Equal("aGVsbG8=", (string?)_calls[2]["data"]);
        var send = _calls[^1];
        Assert.Equal(("556192055310@s.whatsapp.net", "ZG9j", "legenda", "curriculo.pdf", "application/pdf"),
            ((string?)send["to"], (string?)send["document"], (string?)send["caption"], (string?)send["filename"], (string?)send["mime"]));
    }

    [Theory]
    [InlineData("""{"is_in":false,"jid":""}""", "não tem WhatsApp")]
    [InlineData("null", "não retornou resultado")]
    [InlineData("""{"is_in":true,"jid":""}""", "não devolveu JID")]
    public async Task Unreachable_number_is_an_error(string reply, string message)
    {
        var manager = Create((method, _) => method == "ensure" ? LoggedIn : reply);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SendDocumentAsync("55", "61992055310", "", [], "", default));
        Assert.Contains(message, e.Message);
        Assert.DoesNotContain("send_document", Methods);
    }

    [Fact]
    public async Task Typing_failure_and_explicit_jid_do_not_stop_the_send()
    {
        var manager = Create((method, _) => method switch
        {
            "ensure" => LoggedIn,
            "chat_presence" => throw new InvalidOperationException("offline"),
            "upload" => "\"ZG9j\"",
            _ => "null",
        });
        await manager.SendDocumentAsync("55", "1@lid", "", [], "", default);
        Assert.DoesNotContain("is_on_whatsapp", Methods);
        Assert.Equal("send_document", Methods.Last());
    }

    [Fact]
    public async Task Group_messages_are_filtered_and_images_downloaded()
    {
        var manager = Create((method, r) => method switch
        {
            "download" => (string)r["data"]! == "aW1n" ? "\"/9g=\"" : throw new InvalidOperationException("404"),
            _ => LoggedIn,
        });
        var got = new System.Collections.Concurrent.ConcurrentBag<BufferedMessage>();
        await manager.WatchGroupsAsync("55", ["g@g.us"], got.Add, default);

        void Receive(string id, string chat = "g@g.us", string text = "", string caption = "", string? image = null, long length = 10) =>
            manager.HandleEvent(Event(new { @event = "message", phone = "55", id, chat, sender = "s", timestamp = "2026-10-31T08:52:23-03:00", conversation = text, image_caption = caption, image, image_length = length, image_mime = "image/jpeg" }));
        Receive("texto", text: "vaga");
        Receive("outro grupo", chat: "x@g.us", text: "vaga");
        Receive("vazia");
        Receive("imagem", caption: "legenda", image: "aW1n");
        Receive("imagem quebrada", caption: "legenda", image: "eA==");
        Receive("imagem quebrada sem legenda", image: "eA==");
        Receive("imagem enorme", caption: "legenda", image: "aW1n", length: 6 << 20);

        await TestData.WaitForAsync(() => got.Count == 4, "faltou mensagem");
        Assert.Equal(["imagem", "imagem enorme", "imagem quebrada", "texto"], got.Select(m => m.MessageId).Order());
        Assert.Equal([0xFF, 0xD8], got.Single(m => m.MessageId == "imagem").Image!);
        Assert.Equal(DateTimeOffset.Parse("2026-10-31T08:52:23-03:00"), got.First().ReceivedAt);
    }

    [Fact]
    public async Task Qr_comes_as_png_and_a_repeated_request_reuses_the_code()
    {
        var pairs = 0;
        WhatsAppManager manager = null!;
        manager = Create((method, _) =>
        {
            if (method != "pair") return Blank;
            if (++pairs > 1) throw new InvalidOperationException("failed to get qr channel");
            manager.HandleEvent(Event(new { @event = "qr", phone = "55", code = "2@abc" }));
            return "null";
        });
        var png = await manager.GetQrAsync("55", default);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);
        Assert.Equal(png, await manager.GetQrAsync("55", default));

        manager.HandleEvent(Event(new { @event = "qr_end", phone = "55" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.GetQrAsync("55", default));
        await Assert.ThrowsAsync<AlreadyAuthenticatedException>(() => Create((_, _) => LoggedIn).GetQrAsync("55", default));
    }

    [Fact]
    public async Task Status_reflects_the_bridge()
    {
        Assert.Equal(new WhatsAppStatus("55", "authenticated", "55:1@s.whatsapp.net"), await Create((_, _) => LoggedIn).GetStatusAsync("55", default));
        Assert.Equal("unauthenticated", (await Create((_, _) => Blank).GetStatusAsync("55", default)).Status);
        // Pareado mas ainda não usado nesta execução conta como autenticado.
        var devices = await Create((_, _) => """[{"phone":"55","jid":"j","tracked":false,"connected":false,"logged_in":false}]""").ListConnectedAsync(default);
        Assert.Equal("authenticated", Assert.Single(devices).Status);
    }

    // Daqui para baixo, o processo real da ponte.

    [Fact]
    public async Task Real_bridge_refuses_unpaired_number_without_creating_a_device()
    {
        using var dir = new TempDir();
        using var bridge = new WhatsAppBridge(dir.File("wa.db"));
        var manager = new WhatsAppManager(bridge.CallAsync);
        Assert.Empty(await manager.ListConnectedAsync(default));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ListJoinedGroupsAsync("5561999999999", default));
        Assert.Contains("não está pareado", e.Message);
        Assert.Empty(await manager.ListConnectedAsync(default));
        await manager.DisconnectAsync("5561999999999", default); // desconhecido: não é erro
    }

    [Fact]
    public async Task Real_bridge_crash_fails_pending_calls_and_is_reported()
    {
        using var dir = new TempDir();
        var crashed = new TaskCompletionSource();
        using var bridge = new WhatsAppBridge(dir.File("wa.db")) { OnCrash = crashed.SetResult };
        await bridge.CallAsync(new { method = "devices" }, default);
        // "phone" numérico é um pedido inválido, que encerra a ponte.
        await Assert.ThrowsAnyAsync<Exception>(() => bridge.CallAsync(new { method = "devices", phone = 1 }, default));
        await crashed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.CallAsync(new { method = "devices" }, default));
    }

    [Fact]
    public async Task Real_bridge_cancellation_leaves_it_usable()
    {
        using var dir = new TempDir();
        using var bridge = new WhatsAppBridge(dir.File("wa.db"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bridge.CallAsync(new { method = "devices" }, new CancellationToken(true)));
        Assert.Equal(0, (await bridge.CallAsync(new { method = "devices" }, default)).GetArrayLength());
    }
}
