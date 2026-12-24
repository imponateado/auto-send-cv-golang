using AutoSendCv.Domain;

namespace AutoSendCv.Infra.Db;

public class GroupWatchRepository : IGroupWatchRepository
{
    private readonly Database _db;

    public GroupWatchRepository(Database db)
    {
        _db = db;
        db.Execute("""
            CREATE TABLE IF NOT EXISTS watched_groups (
                phone       TEXT NOT NULL,
                group_jid   TEXT NOT NULL,
                group_name  TEXT NOT NULL DEFAULT '',
                created_at  DATETIME NOT NULL,
                PRIMARY KEY (phone, group_jid)
            );

            CREATE TABLE IF NOT EXISTS group_message_buffer (
                message_id   TEXT NOT NULL,
                phone        TEXT NOT NULL,
                group_jid    TEXT NOT NULL,
                sender_jid   TEXT NOT NULL,
                text         TEXT NOT NULL,
                received_at  DATETIME NOT NULL,
                processed_at DATETIME,
                PRIMARY KEY (phone, message_id)
            );
            CREATE INDEX IF NOT EXISTS idx_group_message_buffer_unprocessed
                ON group_message_buffer (processed_at);
            """);
    }

    public List<WatchedGroup> ListWatchedGroups(string phone) =>
        _db.Query("SELECT phone, group_jid, group_name, created_at FROM watched_groups WHERE phone = $phone;",
            r => new WatchedGroup(r.GetString(0), r.GetString(1), r.GetString(2), Database.ParseTime(r.GetString(3))),
            ("$phone", phone));

    public List<string> ListAllWatchedPhones() =>
        _db.Query("SELECT DISTINCT phone FROM watched_groups;", r => r.GetString(0));

    public void SetWatchedGroups(string phone, IReadOnlyList<GroupInfo> groups)
    {
        using var connection = _db.Open();
        using var tx = connection.BeginTransaction();
        Database.Execute(connection, tx, "DELETE FROM watched_groups WHERE phone = $phone;", ("$phone", phone));
        foreach (var group in groups)
        {
            Database.Execute(connection, tx,
                "INSERT INTO watched_groups (phone, group_jid, group_name, created_at) VALUES ($phone, $jid, $name, $now);",
                ("$phone", phone), ("$jid", group.Jid), ("$name", group.Name ?? ""), ("$now", Database.FormatTime(DateTimeOffset.Now)));
        }
        tx.Commit();
    }

    /// <summary>
    /// processed_at é preenchido na própria inserção: quando a linha nasce, a vaga já está no banco vetorial.
    /// </summary>
    public void ArchiveMessages(IReadOnlyList<BufferedMessage> messages)
    {
        if (messages.Count == 0) return;

        using var connection = _db.Open();
        using var tx = connection.BeginTransaction();
        var now = Database.FormatTime(DateTimeOffset.Now);
        foreach (var m in messages)
        {
            Database.Execute(connection, tx, """
                INSERT OR IGNORE INTO group_message_buffer
                    (message_id, phone, group_jid, sender_jid, text, received_at, processed_at)
                VALUES ($id, $phone, $group, $sender, $text, $received, $now);
                """,
                ("$id", m.MessageId), ("$phone", m.Phone), ("$group", m.GroupJid), ("$sender", m.SenderJid),
                ("$text", m.Text), ("$received", Database.FormatTime(m.ReceivedAt)), ("$now", now));
        }
        tx.Commit();
    }
}
