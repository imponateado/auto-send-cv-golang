namespace AutoSendCv.Infra;

/// <summary>
/// Pede transcrição, não interpretação: o texto lido vira vaga indexada ou base do matching, então campo
/// inventado aqui contamina tudo a jusante, inclusive o contato para onde a candidatura é disparada.
/// </summary>
public static class Ocr
{
    public const string VacancyPrompt = """
        Transcreva TODO o texto visível nesta imagem, que é o anúncio de uma vaga de emprego publicado em um grupo de WhatsApp.
        Copie literalmente: cargo, requisitos, local, salário e principalmente o e-mail ou telefone de contato para candidatura.
        Não resuma, não interprete e não complete o que não está escrito.
        Se a imagem não contiver texto legível, responda com uma string vazia.
        """;

    public const string ResumePrompt = """
        Transcreva TODO o texto visível neste documento, que é o currículo de um candidato.
        Copie literalmente: nome, contato, objetivo, experiências, formação, cursos e habilidades, na ordem em que aparecem.
        Não resuma, não interprete e não complete o que não está escrito.
        Se o documento não contiver texto legível, responda com uma string vazia.
        """;
}
