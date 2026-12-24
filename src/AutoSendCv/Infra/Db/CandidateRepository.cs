using AutoSendCv.Domain;
using Microsoft.Data.Sqlite;

namespace AutoSendCv.Infra.Db;

public class CandidateRepository : ICandidateRepository
{
    private const string Columns = "id, email, phone, resume_b64, resume_mime, active, updated_at, candidate_name, candidate_contact, message_template";
    private readonly Database _db;

    /// <summary>
    /// Cria as tabelas de perfil e de candidaturas já feitas. applied_vacancies não é limpa junto com as
    /// vagas: como o id da vaga é o sha256 do texto, guardar o histórico para sempre é o que impede uma
    /// vaga repostada amanhã de gerar uma segunda candidatura.
    /// </summary>
    public CandidateRepository(Database db)
    {
        _db = db;
        db.Execute("""
            CREATE TABLE IF NOT EXISTS candidate_profiles (
                id          TEXT PRIMARY KEY,
                email       TEXT NOT NULL DEFAULT '',
                phone       TEXT NOT NULL DEFAULT '',
                resume_b64  TEXT NOT NULL,
                resume_mime TEXT NOT NULL,
                active      INTEGER NOT NULL DEFAULT 1,
                updated_at  DATETIME NOT NULL,
                candidate_name    TEXT NOT NULL DEFAULT '',
                candidate_contact TEXT NOT NULL DEFAULT '',
                message_template  TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS applied_vacancies (
                candidate_id TEXT NOT NULL,
                vacancy_id   TEXT NOT NULL,
                applied_at   DATETIME NOT NULL,
                PRIMARY KEY (candidate_id, vacancy_id)
            );
            """);

        // CREATE IF NOT EXISTS não altera a tabela de um banco criado antes dessas colunas.
        var existing = db.Query("SELECT name FROM pragma_table_info('candidate_profiles');", r => r.GetString(0));
        foreach (var column in new[] { "candidate_name", "candidate_contact", "message_template" }.Except(existing))
            db.Execute($"ALTER TABLE candidate_profiles ADD COLUMN {column} TEXT NOT NULL DEFAULT '';");
    }

    public CandidateProfile SaveProfile(CandidateProfile profile)
    {
        var saved = profile with { UpdatedAt = DateTimeOffset.Now };
        _db.Execute("""
            INSERT INTO candidate_profiles (id, email, phone, resume_b64, resume_mime, active, updated_at)
            VALUES ($id, $email, $phone, $resume, $mime, $active, $now)
            ON CONFLICT(id) DO UPDATE SET email = excluded.email, phone = excluded.phone, resume_b64 = excluded.resume_b64,
                resume_mime = excluded.resume_mime, active = excluded.active, updated_at = excluded.updated_at;
            """,
            ("$id", saved.Id), ("$email", saved.Email), ("$phone", saved.Phone), ("$resume", saved.ResumeB64),
            ("$mime", saved.ResumeMime), ("$active", saved.Active), ("$now", Database.FormatTime(saved.UpdatedAt)));
        return saved;
    }

    public List<CandidateProfile> ListProfiles() =>
        _db.Query($"SELECT {Columns} FROM candidate_profiles ORDER BY id;", Read);

    public CandidateProfile? GetProfile(string id) =>
        _db.Query($"SELECT {Columns} FROM candidate_profiles WHERE id = $id;", Read, ("$id", id)).FirstOrDefault();

    public bool UpdateMessage(string id, string name, string contact, string template) =>
        _db.Execute("UPDATE candidate_profiles SET candidate_name = $name, candidate_contact = $contact, message_template = $template WHERE id = $id;",
            ("$name", name), ("$contact", contact), ("$template", template), ("$id", id)) > 0;

    public void DeleteProfile(string id) =>
        _db.Execute("DELETE FROM candidate_profiles WHERE id = $id;", ("$id", id));

    public HashSet<string> AppliedVacancyIds(string candidateId) =>
        [.. _db.Query("SELECT vacancy_id FROM applied_vacancies WHERE candidate_id = $id;", r => r.GetString(0), ("$id", candidateId))];

    /// <summary>
    /// OR IGNORE porque o mesmo par pode reaparecer numa corrida entre o match manual e o automático, e
    /// nesse caso a primeira gravação é a que vale.
    /// </summary>
    public void MarkApplied(string candidateId, IReadOnlyCollection<string> vacancyIds)
    {
        if (candidateId == "" || vacancyIds.Count == 0) return;

        using var connection = _db.Open();
        using var tx = connection.BeginTransaction();
        var now = Database.FormatTime(DateTimeOffset.Now);
        foreach (var id in vacancyIds.Where(id => !string.IsNullOrWhiteSpace(id)))
        {
            Database.Execute(connection, tx,
                "INSERT OR IGNORE INTO applied_vacancies (candidate_id, vacancy_id, applied_at) VALUES ($candidate, $vacancy, $now);",
                ("$candidate", candidateId), ("$vacancy", id), ("$now", now));
        }
        tx.Commit();
    }

    private static CandidateProfile Read(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Email = r.GetString(1),
        Phone = r.GetString(2),
        ResumeB64 = r.GetString(3),
        ResumeMime = r.GetString(4),
        Active = r.GetBoolean(5),
        UpdatedAt = Database.ParseTime(r.GetString(6)),
        CandidateName = r.GetString(7),
        CandidateContact = r.GetString(8),
        MessageTemplate = r.GetString(9),
    };
}
