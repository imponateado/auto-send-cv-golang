using System.Runtime.InteropServices;
using AutoSendCv.Domain;

namespace AutoSendCv.Infra.Db;

/// <summary>
/// A busca por similaridade é força bruta: carrega todos os embeddings e calcula o cosseno contra cada um.
/// </summary>
// shortcut: varredura linear, trocar por um índice vetorial acima de ~100 mil vagas.
public class VacancyStore : IVectorStore
{
    /// <summary>Quantos ids entram num IN (...), para não esbarrar no teto de parâmetros do SQLite.</summary>
    private const int IdChunkSize = 500;

    private readonly Database _db;

    public VacancyStore(Database db)
    {
        _db = db;
        db.Execute("""
            CREATE TABLE IF NOT EXISTS vacancies (
                id         TEXT PRIMARY KEY,
                text       TEXT NOT NULL,
                embedding  BLOB NOT NULL,
                created_at DATETIME NOT NULL
            );
            """);
    }

    /// <summary>float32 little-endian, o mesmo formato gravado pela versão em Go.</summary>
    internal static byte[] EncodeEmbedding(float[] vector) => MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();

    internal static float[] DecodeEmbedding(byte[] blob) =>
        blob.Length % 4 == 0
            ? MemoryMarshal.Cast<byte, float>(blob).ToArray()
            : throw new InvalidDataException($"embedding blob tem {blob.Length} bytes, não múltiplo de 4");

    /// <summary>
    /// Devolve 0 para vetores de dimensões diferentes, o que faz a vaga ser ignorada em vez de derrubar a
    /// busca: acontece se OLLAMA_MODEL mudar e sobrarem vetores da dimensão antiga no banco.
    /// </summary>
    internal static float CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length) return 0;
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            double x = a[i], y = b[i];
            dot += x * y;
            normA += x * x;
            normB += y * y;
        }
        return normA == 0 || normB == 0 ? 0 : (float)(dot / (Math.Sqrt(normA) * Math.Sqrt(normB)));
    }

    public void Clear()
    {
        _db.Execute("DELETE FROM vacancies;");
        Log.Print("[VacancyStore] Tabela de vagas limpa com sucesso");
    }

    public HashSet<string> ExistingVacancyIds(IReadOnlyCollection<string> ids)
    {
        var existing = new HashSet<string>();
        foreach (var chunk in ids.Chunk(IdChunkSize))
        {
            var args = chunk.Select((id, i) => ($"${i}", (object)id)).ToArray();
            existing.UnionWith(_db.Query(
                $"SELECT id FROM vacancies WHERE id IN ({string.Join(',', args.Select(a => a.Item1))});",
                r => r.GetString(0), args));
        }
        return existing;
    }

    public void AddVacancies(IReadOnlyList<string> vacancies, IReadOnlyList<float[]> embeddings)
    {
        if (vacancies.Count != embeddings.Count)
            throw new ArgumentException($"size mismatch: got {vacancies.Count} vacancies and {embeddings.Count} embeddings");
        if (vacancies.Count == 0) return;

        using var connection = _db.Open();
        using var tx = connection.BeginTransaction();
        var now = Database.FormatTime(DateTimeOffset.Now);
        for (var i = 0; i < vacancies.Count; i++)
        {
            Database.Execute(connection, tx,
                "INSERT OR REPLACE INTO vacancies (id, text, embedding, created_at) VALUES ($id, $text, $embedding, $now);",
                ("$id", Vacancy.IdOf(vacancies[i])), ("$text", vacancies[i]),
                ("$embedding", EncodeEmbedding(embeddings[i])), ("$now", now));
        }
        tx.Commit();
        Log.Print($"[VacancyStore] {vacancies.Count} vagas persistidas com sucesso");
    }

    public List<Vacancy> SearchSimilarity(float[] queryEmbedding, int limit, float threshold)
    {
        var rows = _db.Query("SELECT id, text, embedding FROM vacancies;",
            r => (Id: r.GetString(0), Text: r.GetString(1), Blob: r.GetFieldValue<byte[]>(2)));

        var candidates = new List<Vacancy>();
        foreach (var (id, text, blob) in rows)
        {
            float score;
            try
            {
                score = CosineSimilarity(queryEmbedding, DecodeEmbedding(blob));
            }
            catch (InvalidDataException e)
            {
                Log.Print($"[VacancyStore] Vaga ID={id} tem embedding corrompido, ignorando: {e.Message}");
                continue;
            }
            Log.Print(FormattableString.Invariant($"[VacancyStore] Vaga ID={id} - Similaridade de Cosseno: {score:F4}"));
            if (score >= threshold) candidates.Add(new Vacancy(0, text, id, score));
        }

        // Sem limite por padrão: o embedding discrimina pouco entre textos do mesmo assunto, então cortar
        // em N seria arbitrário. Quem filtra aptidão de verdade é a LLM, adiante no fluxo.
        var result = candidates.OrderByDescending(v => v.Score)
            .Take(limit > 0 ? limit : int.MaxValue)
            .Select((v, i) => v with { Index = i })
            .ToList();
        Log.Print(FormattableString.Invariant($"[VacancyStore] Busca concluída: {result.Count} de {rows.Count} vagas bateram com o threshold={threshold:F2}"));
        return result;
    }

    /// <summary>Não lê o embedding: não há consulta contra a qual pontuar, então Score fica zerado.</summary>
    public List<Vacancy> ListVacancies() =>
        [.. _db.Query("SELECT id, text FROM vacancies ORDER BY created_at, id;", r => (Id: r.GetString(0), Text: r.GetString(1)))
            .Select((v, i) => new Vacancy(i, v.Text, v.Id, 0))];

    public void DeleteVacancy(string id) =>
        _db.Execute("DELETE FROM vacancies WHERE id = $id;", ("$id", id));
}
