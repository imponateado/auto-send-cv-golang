using AutoSendCv.Prompt;

namespace AutoSendCv.Handlers;

/// <summary>
/// Expõe o MatchPrompt.MD para a aba de edição do painel. O arquivo continua sendo a fonte da verdade: o que
/// for salvo pelo bloco de notas aparece no próximo GET.
/// </summary>
public class PromptHandler
{
    public record PromptRequest(string? Content);

    public record PromptResponse(string Content, string Default, string[] Variables, string File, int MaxLength);

    public void MapRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/match-prompt").WithTags("Prompt");
        group.MapGet("", GetMatchPrompt).WithSummary("Lê o prompt de matching (MatchPrompt.MD)").Produces<PromptResponse>();
        group.MapPut("", SaveMatchPrompt)
            .WithSummary("Salva o prompt de matching (MatchPrompt.MD)")
            .WithDescription("Vale a partir do próximo match. Conteúdo vazio restaura o padrão.")
            .Produces<PromptResponse>().Produces<ErrorResponse>(400);
    }

    private static PromptResponse Payload() =>
        new(MatchPrompt.ReadMatch(), MatchPrompt.DefaultMatch, MatchPrompt.MatchVars, MatchPrompt.MatchFile, MatchPrompt.MaxMatchPrompt);

    private static IResult GetMatchPrompt() => Http.Try($"Failed to read {MatchPrompt.MatchFile}", () => Results.Ok(Payload()));

    private static IResult SaveMatchPrompt(PromptRequest request)
    {
        var content = request.Content ?? "";
        if (MatchPrompt.ValidateMatch(content) is { } error) return Http.Error(400, error);
        return Http.Try($"Failed to write {MatchPrompt.MatchFile}", () =>
        {
            MatchPrompt.SaveMatch(content);
            Log.Print($"[PromptHandler] {MatchPrompt.MatchFile} atualizado pelo painel.");
            return Results.Ok(Payload());
        });
    }
}
