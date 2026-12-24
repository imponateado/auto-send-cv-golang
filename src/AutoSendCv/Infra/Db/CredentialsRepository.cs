using AutoSendCv.Domain;
using Microsoft.Data.Sqlite;

namespace AutoSendCv.Infra.Db;

public class CredentialsRepository : ICredentialsRepository
{
    private const string Columns = "email, provider, refresh_token, client_id, client_secret";
    private readonly Database _db;

    public CredentialsRepository(Database db)
    {
        _db = db;
        db.Execute("""
            CREATE TABLE IF NOT EXISTS candidate_credentials (
                email TEXT PRIMARY KEY,
                provider TEXT NOT NULL,
                refresh_token TEXT NOT NULL,
                client_id TEXT NOT NULL,
                client_secret TEXT NOT NULL,
                created_at DATETIME NOT NULL
            );
            """);
    }

    public void SaveEmailCredentials(EmailCredentials creds) =>
        _db.Execute($"""
            INSERT OR REPLACE INTO candidate_credentials ({Columns}, created_at)
            VALUES ($email, $provider, $refresh, $id, $secret, $now);
            """,
            ("$email", creds.Email), ("$provider", creds.Provider), ("$refresh", creds.RefreshToken),
            ("$id", creds.ClientId), ("$secret", creds.ClientSecret), ("$now", Database.FormatTime(DateTimeOffset.Now)));

    public EmailCredentials GetEmailCredentials(string email) =>
        _db.Query($"SELECT {Columns} FROM candidate_credentials WHERE email = $email;", Read, ("$email", email)).FirstOrDefault()
        ?? throw new KeyNotFoundException($"credentials not found for email: {email}");

    public void DeleteEmailCredentials(string email) =>
        _db.Execute("DELETE FROM candidate_credentials WHERE email = $email;", ("$email", email));

    public List<EmailCredentials> ListEmailCredentials() =>
        _db.Query($"SELECT {Columns} FROM candidate_credentials;", Read);

    private static EmailCredentials Read(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4));
}
