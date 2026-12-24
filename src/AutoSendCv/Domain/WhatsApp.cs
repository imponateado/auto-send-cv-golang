using System.Text.Json.Serialization;

namespace AutoSendCv.Domain;

public record WhatsAppStatus(string Phone, string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Jid);

public record GroupInfo(string Jid, string Name);

public record WatchedGroup(string Phone, string GroupJid, string GroupName, DateTimeOffset CreatedAt);

public record BufferedMessage
{
    public string MessageId { get; init; } = "";
    public string Phone { get; init; } = "";
    public string GroupJid { get; init; } = "";
    public string SenderJid { get; init; } = "";
    public string Text { get; init; } = "";
    public DateTimeOffset ReceivedAt { get; init; }
    public byte[]? Image { get; init; }
    public string ImageMime { get; init; } = "";
}

public interface IGroupWatchRepository
{
    List<WatchedGroup> ListWatchedGroups(string phone);
    List<string> ListAllWatchedPhones();
    void SetWatchedGroups(string phone, IReadOnlyList<GroupInfo> groups);

    /// <summary>
    /// Grava as mensagens que já viraram vaga. É registro histórico de proveniência, não fila de
    /// trabalho: o buffer de trabalho vive em memória no GroupWatcher.
    /// </summary>
    void ArchiveMessages(IReadOnlyList<BufferedMessage> messages);
}

/// <summary>O que o disparo de candidaturas precisa do WhatsApp.</summary>
public interface IWhatsAppSender
{
    Task SendDocumentAsync(string phoneSender, string to, string caption, byte[] file, string filename, CancellationToken ct);
}
