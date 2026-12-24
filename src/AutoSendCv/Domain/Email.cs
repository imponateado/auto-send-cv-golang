namespace AutoSendCv.Domain;

public record EmailCredentials(string Email, string Provider, string RefreshToken, string ClientId, string ClientSecret);

public interface ICredentialsRepository
{
    void SaveEmailCredentials(EmailCredentials creds);

    /// <exception cref="KeyNotFoundException">Não há credenciais para o e-mail.</exception>
    EmailCredentials GetEmailCredentials(string email);
    void DeleteEmailCredentials(string email);
    List<EmailCredentials> ListEmailCredentials();
}

public interface IEmailService
{
    Task SendEmailAsync(string to, string subject, string body, string attachmentB64, string attachmentName, CancellationToken ct);
}
