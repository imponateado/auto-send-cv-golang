using AutoSendCv.Domain;
using AutoSendCv.Infra.Pdf;

namespace AutoSendCv.Handlers;

public class ProcessorHandler(IOrchestrator orchestrator)
{
    /// <summary>Extração, embeddings e LLM de um match avulso.</summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMinutes(10);

    public record MatchRequest(string? FileBase64, string? CandidateEmail, string? CandidatePhone);

    public void MapRoutes(IEndpointRouteBuilder app)
    {
        var vacancies = app.MapGroup("/api/v1/vacancies").WithTags("Vagas");
        vacancies.MapPost("/clear", Clear).WithSummary("Limpa o banco de vagas").Produces<MessageResponse>();
        vacancies.MapGet("", List).WithSummary("Lista todas as vagas").Produces<List<Vacancy>>();
        vacancies.MapDelete("/{id}", DeleteVacancy).WithSummary("Remove uma vaga específica").Produces<MessageResponse>();

        var processor = app.MapGroup("/api/v1").WithTags("Processador");
        processor.MapPost("/match", Match)
            .WithSummary("Executa match de currículo contra banco de vagas")
            .WithDescription("Extrai o texto do currículo em base64, busca vagas compatíveis via LLM e dispara as candidaturas (e-mail ou WhatsApp) automaticamente.")
            .Produces<ProcessResult>().Produces<ErrorResponse>(400).Produces<ErrorResponse>(500);
        processor.MapGet("/matches", ListMatches).WithSummary("Lista o histórico de execuções de match (em memória)").Produces<List<MatchRecord>>();
        processor.MapGet("/matches/{id}", GetMatchRecord).WithSummary("Consulta um item do histórico de matches").Produces<MatchRecord>().Produces<ErrorResponse>(404);
        processor.MapDelete("/matches/{id}", DeleteMatch).WithSummary("Remove um item do histórico de matches").Produces<MessageResponse>().Produces<ErrorResponse>(404);
    }

    private IResult Clear() => Http.Try("Failed to clear vacancies database", () =>
    {
        orchestrator.ClearVacancies();
        return Http.Success("Vacancies database cleared successfully");
    });

    private IResult List() => Http.Try("Failed to list vacancies", () => Results.Ok(orchestrator.ListVacancies()));

    private IResult DeleteVacancy(string id) => Http.Try("Failed to delete vacancy", () =>
    {
        orchestrator.DeleteVacancy(id);
        return Http.Success("Vacancy deleted successfully");
    });

    private async Task<IResult> Match(MatchRequest request)
    {
        if (string.IsNullOrEmpty(request.FileBase64)) return Http.Error(400, "Field 'file_base64' is required");

        return await Http.TryAsync("Failed to match resume", async () =>
        {
            // Prazo próprio em vez do RequestAborted: um disparo começado não pode morrer no meio porque o
            // cliente HTTP desistiu.
            using var timeout = new CancellationTokenSource(MatchTimeout);
            return Results.Ok(await orchestrator.MatchResumeAsync(PdfExtractor.NormalizeBase64(request.FileBase64), "application/pdf",
                request.CandidateEmail ?? "", request.CandidatePhone ?? "", timeout.Token));
        });
    }

    private IResult ListMatches() => Results.Ok(orchestrator.ListMatches());

    private IResult GetMatchRecord(string id) => Http.Try("", () => Results.Ok(orchestrator.GetMatch(id)), code: 404);

    private IResult DeleteMatch(string id) => Http.Try("", () =>
    {
        orchestrator.DeleteMatch(id);
        return Http.Success("Match deleted successfully");
    }, code: 404);
}
