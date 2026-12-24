using System.Text;
using System.Text.RegularExpressions;

namespace AutoSendCv.Prompt;

/// <summary>
/// O prompt de matching em um arquivo editável (MatchPrompt.MD), lido a cada chamada, para que dê para
/// ajustar o critério da IA pelo bloco de notas ou pelo painel sem recompilar nem reiniciar.
/// </summary>
public static partial class MatchPrompt
{
    /// <summary>Relativo ao diretório de trabalho (o mesmo do .env e do db/). Os testes o apontam a um temporário.</summary>
    public static string MatchFile { get; set; } = "MatchPrompt.MD";

    /// <summary>Usado quando o arquivo não existe ou está vazio, e em "Restaurar padrão" no painel.</summary>
    public static readonly string DefaultMatch = ReadDefault();

    public static readonly string[] MatchVars = ["{curriculo}", "{vagas}"];

    /// <summary>O texto vai em toda chamada de matching: um prompt enorme é custo e contexto gastos à toa.</summary>
    public const int MaxMatchPrompt = 20000;

    /// <summary>Substitui {curriculo} quando o currículo vai como anexo (Gemini recebe o PDF inline).</summary>
    public const string ResumeAttached = "(currículo em anexo)";

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex CommentRegex();

    // Só {palavra}: chaves com outro conteúdo (ex.: um JSON de exemplo) são texto.
    [GeneratedRegex(@"\{[\p{L}_]+\}")]
    private static partial Regex VarRegex();

    private static string ReadDefault()
    {
        using var stream = typeof(MatchPrompt).Assembly.GetManifestResourceStream("MatchPrompt.default.md")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// O conteúdo bruto do arquivo, como o usuário escreveu (comentários incluídos), ou
    /// <see cref="DefaultMatch"/> se ele não existir ou estiver vazio.
    /// </summary>
    public static string ReadMatch()
    {
        if (!File.Exists(MatchFile)) return DefaultMatch;
        var text = File.ReadAllText(MatchFile); // já descarta o BOM do bloco de notas
        return string.IsNullOrWhiteSpace(text) ? DefaultMatch : text;
    }

    /// <summary>Cria o arquivo com o texto padrão se ele ainda não existir, para o usuário encontrá-lo.</summary>
    public static void EnsureMatchFile()
    {
        if (!File.Exists(MatchFile)) WriteAtomic(DefaultMatch);
    }

    /// <summary>
    /// Devolve o erro, ou null se o texto serve. Uma variável desconhecida (um {curiculo} digitado
    /// errado) iria literal no prompt.
    /// </summary>
    public static string? ValidateMatch(string text)
    {
        if (text.EnumerateRunes().Count() > MaxMatchPrompt)
            return $"o prompt excede {MaxMatchPrompt} caracteres";
        var unknown = UnknownVars(StripComments(text));
        return unknown.Count == 0 ? null
            : $"variável desconhecida {string.Join(", ", unknown)} no prompt (aceitas: {string.Join(' ', MatchVars)})";
    }

    /// <summary>Valida e grava o arquivo. Texto vazio grava o padrão.</summary>
    public static void SaveMatch(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) text = DefaultMatch;
        if (ValidateMatch(text) is { } error) throw new ArgumentException(error);
        WriteAtomic(text);
    }

    /// <summary>
    /// Grava num temporário e renomeia: um match rodando ao mesmo tempo lê o arquivo antigo ou o novo,
    /// nunca metade.
    /// </summary>
    private static void WriteAtomic(string text)
    {
        var tmp = $"{MatchFile}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, text);
            File.Move(tmp, MatchFile, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    /// <summary>
    /// Monta o prompt final: comentários removidos, {curriculo} e {vagas} substituídos (e acrescentados
    /// no fim se faltarem) e o contrato de resposta anexado. O contrato fica fora do arquivo porque o
    /// parse e o disparo dependem dele: um contact_target fora do formato manda a candidatura para o
    /// número errado.
    /// </summary>
    public static string BuildMatch(string resume, IReadOnlyList<string> vacancies)
    {
        string template;
        try
        {
            template = ReadMatch();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Print($"[Prompt] Falha ao ler {MatchFile}, usando o prompt padrão: {e.Message}");
            template = DefaultMatch;
        }

        template = StripComments(template).Trim();
        if (template == "") template = StripComments(DefaultMatch).Trim();
        if (UnknownVars(template) is { Count: > 0 } unknown)
            Log.Print($"[Prompt] Aviso: {MatchFile} tem variável desconhecida {string.Join(", ", unknown)}, que vai literal para a IA");

        if (!template.Contains("{curriculo}")) template += "\n\nCurrículo do candidato:\n{curriculo}";
        if (!template.Contains("{vagas}")) template += "\n\nLista de vagas:\n{vagas}";

        var list = new StringBuilder();
        for (var i = 0; i < vacancies.Count; i++) list.Append(i).Append(": ").Append(vacancies[i]).Append('\n');

        // Uma passada só: um "{vagas}" escrito dentro do currículo não é substituído de novo.
        var body = VarRegex().Replace(template, m => m.Value switch
        {
            "{curriculo}" => resume,
            "{vagas}" => list.ToString().TrimEnd('\n'),
            _ => m.Value,
        });
        return body + "\n\n" + MatchContract;
    }

    internal static string StripComments(string text) => CommentRegex().Replace(text, "");

    private static List<string> UnknownVars(string text) =>
        [.. VarRegex().Matches(text).Select(m => m.Value).Where(v => !MatchVars.Contains(v))];

    internal const string MatchContract = """
---
Formato da resposta (regras fixas do sistema, prevalecem sobre qualquer instrução acima):
Retorne no formato JSON estruturado quais vagas dão match com o candidato.
Para cada match, identifique: o index da vaga na lista (iniciando em 0), o cargo, o motivo, o canal de contato ('email' ou 'whatsapp') e o email ou telefone de destino indicado no texto da vaga.
O campo 'role' é o cargo copiado do anúncio, sem inventar nem reescrever, porque vai literalmente na mensagem enviada ao recrutador. Se o anúncio não disser o cargo, retorne string vazia.
O campo 'reason' explica em português por que o currículo bate com os requisitos da vaga.
Se o canal de contato for 'whatsapp', o contact_target deve conter APENAS dígitos, incluindo o código do país do Brasil (55) antes do DDD, sem parênteses, espaços ou hífens (ex: "(61) 99205-5310" vira "5561992055310").
Se nenhuma vaga der match, retorne a lista vazia.

A resposta DEVE ser um objeto JSON válido seguindo estritamente este formato:
{
  "matches": [
    {
      "index": 0,
      "role": "cargo copiado do anúncio",
      "reason": "motivo detalhado em português",
      "contact_type": "email" ou "whatsapp",
      "contact_target": "email ou telefone (somente dígitos com código do país se whatsapp)"
    }
  ]
}
""";
}
