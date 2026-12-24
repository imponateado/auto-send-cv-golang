using System.Text;
using AutoSendCv.Domain;

namespace AutoSendCv.Services;

/// <summary>O arquivo log_&lt;timestamp&gt;.txt de cada match, gravado no diretório de trabalho.</summary>
public static class ExecutionLog
{
    private static readonly string Double = new('=', 80);
    private static readonly string Single = new('-', 80);

    /// <summary>
    /// Serializa as escritas: os dois workers do dispatcher anexam desfechos enquanto um match novo pode
    /// estar escrevendo o cabeçalho.
    /// </summary>
    private static readonly Lock Gate = new();

    private static void Append(string filename, string text)
    {
        try
        {
            lock (Gate) File.AppendAllText(filename, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // O log não pode derrubar um match nem um envio.
            Log.Print($"[Orchestrator] Erro ao gravar arquivo de log {filename}: {e.Message}");
        }
    }

    /// <summary>
    /// Registra o desfecho de um envio. Sem isso o arquivo congelaria em "Enfileirado" e o resultado real só
    /// existiria no histórico em memória, que some num restart.
    /// </summary>
    public static void AppendDispatchOutcome(string filename, string channel, string target, string vacancyId, string status)
    {
        if (filename == "") return;
        Append(filename, $"""
            {Single}
            ENVIO CONCLUÍDO: {DateTime.Now:yyyy-MM-dd HH:mm:ss}
            - ID da Vaga: {vacancyId}
            - Canal: {channel}
            - Destino: {target}
            - Status Final: {status}

            """);
    }

    /// <summary>Uma linha identificando a vaga, cortada em 100 caracteres.</summary>
    internal static string SummarizeVacancy(string text)
    {
        var line = OneLine(text);
        return line.EnumerateRunes().Count() > 100 ? Truncate(line, 100) + "..." : line;
    }

    internal static string OneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Corta por caractere Unicode, para não partir um emoji ao meio.</summary>
    internal static string Truncate(string text, int max) => string.Concat(text.EnumerateRunes().Take(max));

    /// <summary>Registra uma execução que terminou antes de confirmar matches.</summary>
    public static void WriteSkipped(string filename, DateTime start, string reason) =>
        Append(filename, $"{Header(start)}Status: {reason}\n{Double}\n");

    public static void Write(string filename, DateTime start, IReadOnlyList<Match> matches, IReadOnlyList<Vacancy> vacancies)
    {
        var b = new StringBuilder(Header(start));
        b.Append($"Vagas processadas no chat: {vacancies.Count}\n");
        b.Append($"Matches confirmados pela LLM: {matches.Count}\n\n");

        // Só o resumo de cada vaga: despejar o texto das centenas pré-filtradas fazia o log passar de 100KB.
        b.Append($"{Double}\nVAGAS APROVADAS NA PRÉ-FILTRAGEM SEMÂNTICA:\n{Single}\n");
        foreach (var v in vacancies)
            b.Append(FormattableString.Invariant($"[{v.Id}] Score: {v.Score:F4} | {SummarizeVacancy(v.Text)}\n"));

        b.Append($"{Double}\nDISPAROS DE CANDIDATURA (Matches Confirmados):\n{Single}\n");
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            b.Append($"[MATCH {i + 1}]\n- ID da Vaga: {m.VacancyId}\n- Tipo de Contato: {m.ContactType}\n");
            b.Append($"- Destino de Envio: {m.ContactTarget}\n- Justificativa da LLM: {m.Reason}\n- Status de Envio: {m.Status}\n");
            b.Append($"- Conteúdo da Vaga:\n{vacancies.FirstOrDefault(v => v.Id == m.VacancyId)?.Text.Trim()}\n\n");
        }
        b.Append(Double).Append('\n');
        Append(filename, b.ToString());
    }

    private static string Header(DateTime start) => $"{Double}\nEXECUÇÃO: {start:yyyy-MM-dd HH:mm:ss}\n{Single}\n";
}
