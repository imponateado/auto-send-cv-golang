using System.Collections.Concurrent;
using System.Text.Json;
using AutoSendCv.Domain;
using QRCoder;

namespace AutoSendCv.Infra.WhatsApp;

/// <summary>O número já está pareado, então não há QR a mostrar.</summary>
public class AlreadyAuthenticatedException() : Exception("already authenticated");

public class WhatsAppManager(BridgeCall call) : IWhatsAppSender
{
    /// <summary>Acima disso a imagem não caberia bem inline na requisição do Gemini.</summary>
    private const long MaxOcrImageBytes = 5 << 20;

    private static readonly TimeSpan MediaDownloadTimeout = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, string> _qrCodes = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _firstCode = new();
    private readonly ConcurrentDictionary<string, (HashSet<string> Jids, Action<BufferedMessage> OnMessage)> _watched = new();

    /// <summary>Quanto tempo o "digitando" fica visível (trocável para o teste não esperar).</summary>
    internal Func<TimeSpan> TypingDuration { get; init; } = DefaultTypingDuration;

    private record ClientState(string Phone, string? Jid, bool Tracked, bool Connected, bool LoggedIn);

    private record OnWhatsApp(bool IsIn, string Jid);

    private record BridgeEvent(string Event, string Phone)
    {
        public string Code { get; init; } = "";
        public string Id { get; init; } = "";
        public string Chat { get; init; } = "";
        public string Sender { get; init; } = "";
        public DateTimeOffset Timestamp { get; init; }
        public string Conversation { get; init; } = "";
        public string ImageCaption { get; init; } = "";
        public string DocumentCaption { get; init; } = "";
        public string ExtendedText { get; init; } = "";
        public byte[]? Image { get; init; }
        public long ImageLength { get; init; }
        public string ImageMime { get; init; } = "";
    }

    private async Task<T?> CallAsync<T>(object request, CancellationToken ct) =>
        (await call(request, ct)).Deserialize<T>(Json.Options);

    private static string StatusOf(ClientState state) =>
        state.LoggedIn ? "authenticated" : state.Connected ? "connecting" : "unauthenticated";

    /// <summary>
    /// Conecta o número e devolve o estado. create decide o que fazer sem device pareado: o pareamento e a
    /// consulta de status precisam de um em branco; o resto precisa de um erro claro.
    /// </summary>
    private async Task<ClientState> EnsureClientAsync(string phone, bool create, CancellationToken ct) =>
        (await CallAsync<ClientState>(new { method = "ensure", phone, create }, ct))!;

    /// <summary>Inicia o pareamento e devolve o QR em PNG.</summary>
    public async Task<byte[]> GetQrAsync(string phone, CancellationToken ct)
    {
        if ((await EnsureClientAsync(phone, create: true, ct)).LoggedIn) throw new AlreadyAuthenticatedException();

        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _firstCode[phone] = first;
        try
        {
            await call(new { method = "pair", phone, create = true }, ct);
        }
        catch (InvalidOperationException) when (_qrCodes.TryGetValue(phone, out var current))
        {
            return RenderQr(current); // pareamento já em andamento
        }

        try
        {
            return RenderQr(await first.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("timeout waiting for QR code generation");
        }
    }

    private static byte[] RenderQr(string code)
    {
        using var data = QRCodeGenerator.GenerateQrCode(code, QRCodeGenerator.ECCLevel.M);
        return new PngByteQRCode(data).GetGraphic(pixelsPerModule: 8);
    }

    public async Task<WhatsAppStatus> GetStatusAsync(string phone, CancellationToken ct)
    {
        try
        {
            var state = await EnsureClientAsync(phone, create: true, ct);
            return new WhatsAppStatus(phone, StatusOf(state), state.Jid);
        }
        catch (InvalidOperationException e)
        {
            Log.Print($"[WhatsApp] Falha ao consultar status de {phone}: {e.Message}");
            return new WhatsAppStatus(phone, "unauthenticated", null);
        }
    }

    /// <summary>Todo número já pareado, sem conectar nenhum que não esteja rodando.</summary>
    public async Task<List<WhatsAppStatus>> ListConnectedAsync(CancellationToken ct) =>
        [.. (await CallAsync<List<ClientState>>(new { method = "devices" }, ct))!
            .Select(d => new WhatsAppStatus(d.Phone, d.Tracked ? StatusOf(d) : "authenticated", d.Jid))];

    public async Task<List<GroupInfo>> ListJoinedGroupsAsync(string phone, CancellationToken ct) =>
        (await CallAsync<List<GroupInfo>>(new { method = "groups", phone }, ct))!;

    /// <summary>
    /// Substitui o conjunto de grupos observados do número: mensagens deles passam a ir para onMessage.
    /// </summary>
    public async Task WatchGroupsAsync(string phone, IEnumerable<string> jids, Action<BufferedMessage> onMessage, CancellationToken ct)
    {
        // Antes de conectar: as mensagens represadas chegam logo após a conexão.
        _watched[phone] = ([.. jids], onMessage);
        await EnsureClientAsync(phone, create: false, ct);
    }

    /// <summary>Trata um evento da ponte. Não espera rede: quem chama é o laço de leitura dela.</summary>
    public void HandleEvent(JsonElement json)
    {
        var e = json.Deserialize<BridgeEvent>(Json.Options)!;
        switch (e.Event)
        {
            case "qr":
                _qrCodes[e.Phone] = e.Code;
                if (_firstCode.TryRemove(e.Phone, out var first)) first.TrySetResult(e.Code);
                break;
            case "qr_end":
                _qrCodes.TryRemove(e.Phone, out _);
                break;
            case "message":
                OnGroupMessage(e);
                break;
        }
    }

    private void OnGroupMessage(BridgeEvent e)
    {
        if (!_watched.TryGetValue(e.Phone, out var watch) || !watch.Jids.Contains(e.Chat)) return;

        var message = new BufferedMessage
        {
            MessageId = e.Id,
            Phone = e.Phone,
            GroupJid = e.Chat,
            SenderJid = e.Sender,
            Text = ExtractText(e.Conversation, e.ImageCaption, e.DocumentCaption, e.ExtendedText),
            ReceivedAt = e.Timestamp.ToLocalTime(),
        };

        // Vaga postada como print: a imagem vai junto da legenda, para o OCR acontecer no flush. Acima do
        // teto segue pelo caminho de texto, onde a legenda sozinha ainda vira vaga.
        // shortcut: um download por imagem, sem teto de concorrência; pôr um semáforo se as rajadas passarem de dezenas.
        if (e.Image is not null && e.ImageLength <= MaxOcrImageBytes)
            _ = DownloadImageAsync(e.Phone, e.Image, message with { ImageMime = e.ImageMime }, watch.OnMessage);
        else if (message.Text != "")
            watch.OnMessage(message);
    }

    private async Task DownloadImageAsync(string phone, byte[] image, BufferedMessage message, Action<BufferedMessage> onMessage)
    {
        try
        {
            using var timeout = new CancellationTokenSource(MediaDownloadTimeout);
            var data = await CallAsync<byte[]>(new { method = "download", phone, data = image }, timeout.Token);
            message = message with { Image = data };
        }
        catch (Exception e)
        {
            Log.Print($"[WhatsApp] Falha ao baixar imagem da mensagem {message.MessageId}: {e.Message}");
            if (message.Text == "") return; // com legenda, ela sozinha ainda vale uma vaga
        }
        onMessage(message);
    }

    /// <summary>O primeiro texto presente: conversa simples, legenda de imagem/documento ou texto formatado.</summary>
    internal static string ExtractText(params string[] candidates) => candidates.FirstOrDefault(t => t != "") ?? "";

    /// <summary>
    /// Um destino com "@" já é um JID. Senão é telefone: ficam só os dígitos e, com até 11, assume Brasil.
    /// </summary>
    // shortcut: DDI 55 fixo, tornar configurável se houver destino fora do Brasil.
    internal static string BuildRecipientJid(string to)
    {
        if (to.Contains('@')) return to;
        var digits = string.Concat(to.Where(char.IsAsciiDigit));
        return (digits.Length <= 11 ? "55" + digits : digits) + "@s.whatsapp.net";
    }

    /// <summary>
    /// O JID canônico com que o WhatsApp realmente endereça o destinatário, consultando o servidor.
    /// Não dá para mandar direto para o número: desde a migração para LID o whatsmeow precisa traduzi-lo, e
    /// só consegue sozinho se ele já estiver no cache local, o que nunca acontece com um recrutador lido do
    /// texto de uma vaga. De quebra resolve o nono dígito, que muitas contas antigas não têm.
    /// </summary>
    private async Task<string> ResolveRecipientAsync(string phone, string to, CancellationToken ct)
    {
        var jid = BuildRecipientJid(to);
        if (to.Contains('@')) return jid;

        var number = jid[..jid.IndexOf('@')];
        var result = await CallAsync<OnWhatsApp>(new { method = "is_on_whatsapp", phone, to = number }, ct)
            ?? throw new InvalidOperationException($"número {number} não retornou resultado na consulta ao WhatsApp");
        if (!result.IsIn) throw new InvalidOperationException($"número {number} não tem WhatsApp");
        if (result.Jid == "") throw new InvalidOperationException($"WhatsApp não devolveu JID canônico para {number}");
        if (result.Jid != jid) Log.Print($"[WhatsApp] Número {number} resolvido para {result.Jid} pelo servidor");
        return result.Jid;
    }

    /// <summary>Desloga e apaga a sessão do número.</summary>
    public async Task DisconnectAsync(string phone, CancellationToken ct)
    {
        await call(new { method = "disconnect", phone }, ct);
        _qrCodes.TryRemove(phone, out _);
    }

    /// <summary>
    /// Mostra "digitando" antes do envio, para a candidatura não chegar com cara de disparo automático.
    /// Falha aqui é cosmética: só é logada, não pode impedir a candidatura de sair.
    /// </summary>
    private async Task SendTypingIndicatorAsync(string phone, string to, CancellationToken ct)
    {
        try
        {
            await call(new { method = "chat_presence", phone, to, composing = true }, ct);
            await Task.Delay(TypingDuration(), ct);
            await call(new { method = "chat_presence", phone, to, composing = false }, ct);
        }
        catch (InvalidOperationException e)
        {
            Log.Print($"[WhatsApp] não foi possível enviar presença 'digitando' para {to}: {e.Message}");
        }
    }

    /// <summary>3 a 7 segundos, tempo plausível para alguém escrever uma mensagem curta.</summary>
    internal static TimeSpan DefaultTypingDuration() => TimeSpan.FromMilliseconds(Random.Shared.Next(3000, 7001));

    public async Task SendDocumentAsync(string phoneSender, string to, string caption, byte[] file, string filename, CancellationToken ct)
    {
        // A autenticação termina um pouco depois da conexão: dá até 4 s antes de desistir.
        var state = await EnsureClientAsync(phoneSender, create: false, ct);
        for (var i = 0; i < 20 && !(state.Connected && state.LoggedIn); i++)
        {
            await Task.Delay(200, ct);
            state = await EnsureClientAsync(phoneSender, create: false, ct);
        }
        if (!state.LoggedIn) throw new InvalidOperationException("candidate whatsapp client is not authenticated");

        var target = await ResolveRecipientAsync(phoneSender, to, ct);
        var document = await CallAsync<byte[]>(new { method = "upload", phone = phoneSender, data = file }, ct);
        await SendTypingIndicatorAsync(phoneSender, target, ct);
        await call(new { method = "send_document", phone = phoneSender, to = target, document, caption, filename, mime = "application/pdf" }, ct);
    }
}
