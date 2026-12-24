using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AutoSendCv.Domain;

/// <summary>
/// O currículo guardado de um candidato, com o canal por onde as candidaturas dele saem. É o que
/// permite ao flush rodar o match sozinho, sem ninguém reenviar o PDF.
/// </summary>
public record CandidateProfile
{
    public string Id { get; init; } = "";
    public string Email { get; init; } = "";
    public string Phone { get; init; } = "";

    /// <summary>Nunca sai em JSON: é o PDF inteiro.</summary>
    [JsonIgnore] public string ResumeB64 { get; init; } = "";
    public string ResumeMime { get; init; } = "";
    public bool Active { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Nome e contato da pessoa do currículo, para a mensagem ao recrutador.</summary>
    public string CandidateName { get; init; } = "";
    public string CandidateContact { get; init; } = "";

    /// <summary>Vazio usa <see cref="MessageTemplates.Default"/>.</summary>
    public string MessageTemplate { get; init; } = "";

    /// <summary>
    /// A identidade do candidato: o e-mail quando existe, senão o telefone. Vale como chave do perfil
    /// e do registro de candidaturas, para o match manual e o automático compartilharem o histórico.
    /// </summary>
    public static string ProfileId(string email, string phone) => email != "" ? email : phone;
}

public static partial class MessageTemplates
{
    /// <summary>
    /// Quem envia (número/e-mail do perfil) não é a pessoa do currículo, então o texto avisa que é
    /// intermediação e manda responder ao contato dela.
    /// </summary>
    public const string Default = "{saudacao},\n\nEstou intermediando uma candidatura {vaga}. O currículo está em anexo, com o contato direto da pessoa candidata. Por favor, responda a ela por esse contato e não a este número.";

    /// <summary>{vaga} vira "à vaga de &lt;cargo&gt;" (ou "à vaga divulgada" sem cargo).</summary>
    public static readonly string[] Vars = ["{saudacao}", "{vaga}", "{cargo}", "{nome}", "{contato}"];

    public const int MaxLength = 1000;

    [GeneratedRegex(@"\{[^{}]*\}")]
    public static partial Regex VarRegex();

    /// <summary>
    /// Devolve o erro, ou null se o texto serve. Recusa variável desconhecida porque um {nome}
    /// digitado errado sairia literal para o recrutador.
    /// </summary>
    public static string? Validate(string template)
    {
        if (template.EnumerateRunes().Count() > MaxLength)
            return $"message_template exceeds {MaxLength} characters";
        var unknown = VarRegex().Matches(template).FirstOrDefault(m => !Vars.Contains(m.Value));
        return unknown is null ? null : $"unknown variable {unknown.Value} in message_template (allowed: {string.Join(' ', Vars)})";
    }
}

public interface ICandidateRepository
{
    /// <summary>Grava o perfil e devolve-o com o UpdatedAt preenchido.</summary>
    CandidateProfile SaveProfile(CandidateProfile profile);
    List<CandidateProfile> ListProfiles();
    void DeleteProfile(string id);
    CandidateProfile? GetProfile(string id);

    /// <summary>Devolve false quando o perfil não existe.</summary>
    bool UpdateMessage(string id, string name, string contact, string template);

    /// <summary>As vagas às quais o candidato já se candidatou, para não repetir o disparo.</summary>
    HashSet<string> AppliedVacancyIds(string candidateId);
    void MarkApplied(string candidateId, IReadOnlyCollection<string> vacancyIds);
}
