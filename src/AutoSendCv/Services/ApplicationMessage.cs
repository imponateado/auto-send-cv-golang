using AutoSendCv.Config;
using AutoSendCv.Domain;

namespace AutoSendCv.Services;

/// <summary>O texto que o recrutador recebe.</summary>
public static class ApplicationMessage
{
    /// <summary>
    /// O fuso que decide a saudação. O padrão é Brasil, e não o do sistema, porque em container ele costuma
    /// ser UTC e a saudação sairia três horas adiantada.
    /// </summary>
    internal static readonly TimeZoneInfo MessageTimeZone = LoadMessageTimeZone();

    private static TimeZoneInfo LoadMessageTimeZone()
    {
        var name = AppConfig.EnvOrDefault("MESSAGE_TZ", "America/Sao_Paulo");
        if (TimeZoneInfo.TryFindSystemTimeZoneById(name, out var zone)) return zone;
        Log.Print($"[Orchestrator] MESSAGE_TZ \"{name}\" inválido, usando o fuso do sistema");
        return TimeZoneInfo.Local;
    }

    private static string Greeting(DateTimeOffset now) => TimeZoneInfo.ConvertTime(now, MessageTimeZone).Hour switch
    {
        < 5 or >= 18 => "Boa noite",
        < 12 => "Bom dia",
        _ => "Boa tarde",
    };

    /// <summary>O cargo vindo da LLM em uma linha só e curto o bastante para um assunto de e-mail.</summary>
    internal static string SanitizeRole(string role) =>
        ExecutionLog.Truncate(ExecutionLog.OneLine(role), 80).TrimEnd();

    /// <summary>
    /// A mensagem a partir do template do perfil (ou o padrão), a mesma nos dois canais. O motivo do match
    /// não entra: é raciocínio interno da LLM, escrito para o log.
    /// </summary>
    public static string Body(CandidateProfile? profile, string role, DateTimeOffset now)
    {
        var template = profile?.MessageTemplate is { Length: > 0 } custom ? custom : MessageTemplates.Default;
        // Uma passada só: chaves dentro do cargo ou do nome não são substituídas de novo.
        return MessageTemplates.VarRegex().Replace(template, m => m.Value switch
        {
            "{saudacao}" => Greeting(now),
            "{vaga}" => role == "" ? "à vaga divulgada" : "à vaga de " + role,
            "{cargo}" => role,
            "{nome}" => profile?.CandidateName ?? "",
            "{contato}" => profile?.CandidateContact ?? "",
            _ => m.Value,
        });
    }

    public static string Subject(string role) => role == "" ? "Candidatura" : "Candidatura - " + role;
}
