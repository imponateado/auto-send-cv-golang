using AutoSendCv.Domain;
using AutoSendCv.Services;

namespace AutoSendCv.Tests;

public class ApplicationMessageTests
{
    private const string Tail = " O currículo está em anexo, com o contato direto da pessoa candidata. Por favor, responda a ela por esse contato e não a este número.";

    private static DateTimeOffset At(int hour) => new(2026, 8, 30, hour, 0, 0, TimeSpan.FromHours(-3));

    [Theory]
    [InlineData(3, "Dev Backend", "Boa noite,\n\nEstou intermediando uma candidatura à vaga de Dev Backend.")]
    [InlineData(9, "Dev Backend", "Bom dia,\n\nEstou intermediando uma candidatura à vaga de Dev Backend.")]
    [InlineData(12, "Dev Backend", "Boa tarde,\n\nEstou intermediando uma candidatura à vaga de Dev Backend.")]
    [InlineData(18, "Dev Backend", "Boa noite,\n\nEstou intermediando uma candidatura à vaga de Dev Backend.")]
    [InlineData(9, "", "Bom dia,\n\nEstou intermediando uma candidatura à vaga divulgada.")]
    public void Default_message(int hour, string role, string want)
    {
        Assert.Equal(want + Tail, ApplicationMessage.Body(null, role, At(hour)));
        // Segue o fuso configurado, não o do relógio que chega.
        Assert.Equal(want + Tail, ApplicationMessage.Body(null, role, At(hour).ToUniversalTime()));
    }

    [Fact]
    public void Custom_template()
    {
        var p = new CandidateProfile { CandidateName = "Ana", CandidateContact = "5561900000000", MessageTemplate = "{saudacao}! {nome} ({contato}) {vaga}/{cargo}." };
        Assert.Equal("Bom dia! Ana (5561900000000) à vaga de Dev/Dev.", ApplicationMessage.Body(p, "Dev", At(9)));
        Assert.Equal(ApplicationMessage.Body(null, "Dev", At(9)), ApplicationMessage.Body(new(), "Dev", At(9)));
        Assert.Equal("[]", ApplicationMessage.Body(new() { MessageTemplate = "[{nome}]" }, "", At(9)));
    }

    [Fact]
    public void Role_becomes_one_short_line()
    {
        Assert.Equal("Dev Backend Java", ApplicationMessage.SanitizeRole("  Dev\nBackend\tJava  "));
        Assert.Equal(new string('ç', 80), ApplicationMessage.SanitizeRole(new string('ç', 200)));
        Assert.Equal("Candidatura", ApplicationMessage.Subject(""));
    }
}
