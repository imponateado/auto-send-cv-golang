using System.Security.Cryptography;
using System.Text;

namespace AutoSendCv.Domain;

/// <summary>
/// Uma vaga do banco vetorial. Id é a identidade estável; Index é só a posição no resultado da consulta.
/// </summary>
public record Vacancy(int Index, string Text, string Id, float Score)
{
    /// <summary>
    /// O sha256 do texto sem espaços nas pontas. É o que deduplica a mesma vaga repostada no grupo.
    /// </summary>
    public static string IdOf(string text) =>
        "vac_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Trim())));
}

public interface IVectorStore
{
    void Clear();
    HashSet<string> ExistingVacancyIds(IReadOnlyCollection<string> ids);
    void AddVacancies(IReadOnlyList<string> vacancies, IReadOnlyList<float[]> embeddings);

    /// <summary>limit &lt;= 0 significa sem limite.</summary>
    List<Vacancy> SearchSimilarity(float[] queryEmbedding, int limit, float threshold);
    List<Vacancy> ListVacancies();
    void DeleteVacancy(string id);
}
