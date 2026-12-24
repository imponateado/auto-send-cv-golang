using AutoSendCv.Domain;
using AutoSendCv.Infra.WhatsApp;

namespace AutoSendCv.Handlers;

public class CredentialsHandler(ICredentialsRepository credentials, WhatsAppManager whatsApp)
{
    private const string PhoneRequired = "Query parameter 'phone' is required";

    public record RegisterRequest(string? Email, string? Provider, string? RefreshToken, string? ClientId, string? ClientSecret);

    /// <summary>O que sai na API: nunca o refresh_token nem o client_secret.</summary>
    public record CredentialSummary(string Email, string Provider);

    public void MapRoutes(IEndpointRouteBuilder app)
    {
        var creds = app.MapGroup("/api/v1/credentials").WithTags("Credenciais");
        creds.MapPost("", RegisterCredentials).WithSummary("Registra credenciais OAuth2 de um candidato").Produces<MessageResponse>().Produces<ErrorResponse>(400);
        creds.MapGet("", ListCredentials).WithSummary("Lista as contas cadastradas, sem os segredos").Produces<List<CredentialSummary>>();
        creds.MapGet("/{email}", GetCredentials).WithSummary("Consulta uma conta, sem os segredos").Produces<CredentialSummary>().Produces<ErrorResponse>(404);
        creds.MapDelete("/{email}", DeleteCredentials).WithSummary("Remove uma conta").Produces<MessageResponse>();

        var wa = app.MapGroup("/api/v1/whatsapp").WithTags("WhatsApp");
        wa.MapGet("/connections", ListWhatsAppConnections).WithSummary("Lista os números já pareados").Produces<List<WhatsAppStatus>>();
        wa.MapGet("/qr", GetWhatsAppQr).WithSummary("QR Code de pareamento (PNG)").Produces(200, contentType: "image/png");
        wa.MapGet("/status", GetWhatsAppStatus).WithSummary("Status da sessão").Produces<WhatsAppStatus>();
        wa.MapPost("/disconnect", DisconnectWhatsApp).WithSummary("Desloga e apaga a sessão").Produces<MessageResponse>();
    }

    private IResult RegisterCredentials(RegisterRequest r)
    {
        if (string.IsNullOrEmpty(r.Email) || string.IsNullOrEmpty(r.Provider) || string.IsNullOrEmpty(r.RefreshToken)
            || string.IsNullOrEmpty(r.ClientId) || string.IsNullOrEmpty(r.ClientSecret))
            return Http.Error(400, "Fields 'email', 'provider', 'refresh_token', 'client_id', and 'client_secret' are all required");

        var provider = r.Provider.ToLowerInvariant();
        if (provider is not ("google" or "microsoft")) return Http.Error(400, "Provider must be either 'google' or 'microsoft'");

        return Http.Try("Failed to save credentials", () =>
        {
            credentials.SaveEmailCredentials(new EmailCredentials(r.Email, provider, r.RefreshToken, r.ClientId, r.ClientSecret));
            return Http.Success("Credentials registered successfully");
        });
    }

    private IResult DeleteCredentials(string email) => Http.Try("Failed to delete credentials", () =>
    {
        credentials.DeleteEmailCredentials(email);
        return Http.Success("Credentials deleted successfully");
    });

    private IResult ListCredentials() => Http.Try("Failed to list credentials", () =>
        Results.Ok(credentials.ListEmailCredentials().Select(c => new CredentialSummary(c.Email, c.Provider))));

    private IResult GetCredentials(string email) => Http.Try("", () =>
    {
        var c = credentials.GetEmailCredentials(email);
        return Results.Ok(new CredentialSummary(c.Email, c.Provider));
    }, code: 404);

    private async Task<IResult> GetWhatsAppQr(string? phone, HttpResponse response, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(phone)) return Http.Error(400, PhoneRequired);
        return await Http.TryAsync("Failed to generate QR code", async () =>
        {
            try
            {
                var png = await whatsApp.GetQrAsync(phone, ct);
                response.Headers.CacheControl = "no-store";
                return Results.Bytes(png, "image/png");
            }
            catch (AlreadyAuthenticatedException)
            {
                return Http.Success("WhatsApp is already connected for this phone");
            }
        });
    }

    private async Task<IResult> GetWhatsAppStatus(string? phone, CancellationToken ct) =>
        string.IsNullOrEmpty(phone)
            ? Http.Error(400, PhoneRequired)
            : await Http.TryAsync("Failed to check status", async () => Results.Ok(await whatsApp.GetStatusAsync(phone, ct)));

    private Task<IResult> ListWhatsAppConnections(CancellationToken ct) =>
        Http.TryAsync("Failed to list connections", async () => Results.Ok(await whatsApp.ListConnectedAsync(ct)));

    private async Task<IResult> DisconnectWhatsApp(string? phone, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(phone)) return Http.Error(400, PhoneRequired);
        return await Http.TryAsync("Failed to disconnect", async () =>
        {
            await whatsApp.DisconnectAsync(phone, ct);
            return Http.Success("WhatsApp disconnected successfully");
        });
    }
}
