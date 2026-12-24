using System.Buffers.Text;
using AutoSendCv.Domain;
using AutoSendCv.Infra.Pdf;

namespace AutoSendCv.Handlers;

public class CandidateHandler(ICandidateRepository repo)
{
    public record SaveRequest(string? FileBase64, string? Email, string? Phone, bool? Active);

    public record MessageRequest(string? CandidateName, string? CandidateContact, string? MessageTemplate);

    public record DefaultMessageResponse(string Template, string[] Variables);

    public void MapRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/candidates").WithTags("Candidatos");
        group.MapPost("", SaveProfile)
            .WithSummary("Salva o currículo do candidato para match automático")
            .WithDescription("A partir daí, todo flush que indexa vagas novas dispara o match sozinho, sem reenvio do PDF.")
            .Produces<CandidateProfile>().Produces<ErrorResponse>(400);
        group.MapGet("", ListProfiles).WithSummary("Lista os candidatos com currículo salvo").Produces<List<CandidateProfile>>();
        group.MapDelete("/{id}", DeleteProfile)
            .WithSummary("Remove o currículo salvo de um candidato")
            .WithDescription("O histórico de candidaturas já feitas é preservado.")
            .Produces<MessageResponse>();
        group.MapPut("/{id}/message", UpdateMessage)
            .WithSummary("Configura a mensagem de candidatura de um perfil").Produces<ErrorResponse>(400).Produces<ErrorResponse>(404);
        group.MapGet("/default-message", DefaultMessage).WithSummary("Texto padrão da mensagem de candidatura").Produces<DefaultMessageResponse>();
    }

    private IResult SaveProfile(SaveRequest request)
    {
        var email = request.Email?.Trim() ?? "";
        var phone = request.Phone?.Trim() ?? "";
        if (email == "" && phone == "")
            return Http.Error(400, "At least one of 'email' or 'phone' is required: without it there is no candidate identity nor a channel to apply through");
        if (string.IsNullOrEmpty(request.FileBase64)) return Http.Error(400, "Field 'file_base64' is required");

        // Currículo inválido aqui viraria falha silenciosa lá na frente, num flush que ninguém está olhando.
        var resume = PdfExtractor.NormalizeBase64(request.FileBase64);
        if (!Base64.IsValid(resume)) return Http.Error(400, "Field 'file_base64' is not valid base64");

        return Http.Try("Failed to save candidate profile", () => Results.Ok(repo.SaveProfile(new CandidateProfile
        {
            Id = CandidateProfile.ProfileId(email, phone),
            Email = email,
            Phone = phone,
            ResumeB64 = resume,
            ResumeMime = "application/pdf",
            Active = request.Active ?? true,
        })));
    }

    private IResult ListProfiles() => Http.Try("Failed to list candidate profiles", () => Results.Ok(repo.ListProfiles()));

    private IResult DeleteProfile(string id) => Http.Try("Failed to delete candidate profile", () =>
    {
        repo.DeleteProfile(id);
        return Http.Success("Candidate profile deleted successfully");
    });

    /// <summary>Não exige o reenvio do currículo. Template vazio volta ao texto padrão.</summary>
    private IResult UpdateMessage(string id, MessageRequest request)
    {
        var template = request.MessageTemplate ?? "";
        if (MessageTemplates.Validate(template) is { } error) return Http.Error(400, error);

        return Http.Try("Failed to update message", () =>
            repo.UpdateMessage(id, request.CandidateName?.Trim() ?? "", request.CandidateContact?.Trim() ?? "", template)
                ? Results.Ok(new { status = "success" })
                : Http.Error(404, "Candidate profile not found"));
    }

    private static IResult DefaultMessage() => Results.Ok(new DefaultMessageResponse(MessageTemplates.Default, MessageTemplates.Vars));
}
