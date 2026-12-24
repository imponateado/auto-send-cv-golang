using AutoSendCv.Prompt;

namespace AutoSendCv.Tests;

[Collection("MatchPrompt")] // MatchFile é estático: estes testes não rodam em paralelo entre si
public class MatchPromptTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _old = MatchPrompt.MatchFile;
    private readonly string _path;

    public MatchPromptTests() => _path = MatchPrompt.MatchFile = _dir.File("MatchPrompt.MD");

    public void Dispose()
    {
        MatchPrompt.MatchFile = _old;
        _dir.Dispose();
    }

    [Fact]
    public void Build_rereads_the_file_on_every_call()
    {
        File.WriteAllText(_path, "Primeira versão.\nCV: {curriculo}\nVagas:\n{vagas}");
        var got = MatchPrompt.BuildMatch("Fulano, dev Go", ["Vaga A", "Vaga B"]);
        Assert.Equal("Primeira versão.\nCV: Fulano, dev Go\nVagas:\n0: Vaga A\n1: Vaga B\n\n" + MatchPrompt.MatchContract, got);

        File.WriteAllText(_path, "Segunda versão. {curriculo} {vagas}");
        Assert.StartsWith("Segunda versão. x 0: y", MatchPrompt.BuildMatch("x", ["y"]));
    }

    [Fact]
    public void Build_appends_missing_variables_in_order()
    {
        File.WriteAllText(_path, "Só vagas remotas.");
        var got = MatchPrompt.BuildMatch("CURRICULO", ["VAGA"]);
        Assert.True(got.IndexOf("CURRICULO") is var c and > 0 && got.IndexOf("0: VAGA") > c && got.IndexOf(MatchPrompt.MatchContract) > got.IndexOf("0: VAGA"));
    }

    [Fact]
    public void Build_strips_comments_and_bom()
    {
        File.WriteAllText(_path, "\ufeff<!-- nota pra mim: {curriculo} -->Critério. {vagas}");
        var got = MatchPrompt.BuildMatch("CV", ["V"]);
        Assert.StartsWith("Critério.", got);
        Assert.Contains("Currículo do candidato:\nCV", got); // o do comentário não conta
    }

    [Fact]
    public void Build_does_not_replace_inside_substituted_text()
    {
        File.WriteAllText(_path, "{curriculo}\n{vagas}");
        Assert.Contains("meu cv cita {vagas}", MatchPrompt.BuildMatch("meu cv cita {vagas}", ["V"]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n")]
    [InlineData("<!-- só comentário -->")]
    public void Build_falls_back_to_the_default(string? content)
    {
        if (content is not null) File.WriteAllText(_path, content);
        Assert.StartsWith("Você é um assistente de recrutamento", MatchPrompt.BuildMatch("cv", []));
    }

    [Fact]
    public void Validation()
    {
        Assert.Null(MatchPrompt.ValidateMatch(MatchPrompt.DefaultMatch));
        Assert.All(MatchPrompt.MatchVars, v => Assert.Contains(v, MatchPrompt.StripComments(MatchPrompt.DefaultMatch)));
        Assert.Null(MatchPrompt.ValidateMatch("<!-- {xyz} --> ok"));
        Assert.Null(MatchPrompt.ValidateMatch("""{"a": 1}"""));
        Assert.NotNull(MatchPrompt.ValidateMatch("{curiculo}"));
        Assert.NotNull(MatchPrompt.ValidateMatch(new string('a', MatchPrompt.MaxMatchPrompt + 1)));
    }

    [Fact]
    public void Save_and_ensure()
    {
        MatchPrompt.EnsureMatchFile();
        Assert.Equal(MatchPrompt.DefaultMatch, File.ReadAllText(_path));

        MatchPrompt.SaveMatch("Novo {vagas}");
        MatchPrompt.EnsureMatchFile(); // não sobrescreve o que o usuário escreveu
        Assert.Throws<ArgumentException>(() => MatchPrompt.SaveMatch("{errado}"));
        Assert.Equal("Novo {vagas}", MatchPrompt.ReadMatch());

        MatchPrompt.SaveMatch("   ");
        Assert.Equal(MatchPrompt.DefaultMatch, MatchPrompt.ReadMatch());
        Assert.Single(Directory.GetFiles(_dir.Path)); // nenhum temporário largado
    }
}
