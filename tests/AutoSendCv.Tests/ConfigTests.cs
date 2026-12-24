using AutoSendCv.Config;

namespace AutoSendCv.Tests;

public class ConfigTests
{
    [Fact]
    public void ParseEnv_reads_values_quotes_and_keeps_system_precedence()
    {
        Environment.SetEnvironmentVariable("TEST_PRESERVED", "system-value");

        AppConfig.ParseEnv("""

            # This is a comment
            TEST_PORT = 9000
            TEST_ENV=staging
            sem igual
            TEST_QUOTED = "double-quoted"
            TEST_SINGLE_QUOTED = 'single-quoted'
            TEST_PRESERVED = env-file-value
            TEST_URL=http://x/?a=b
            TEST_EMPTY=
            """.Split('\n'));

        Assert.Equal("9000", Environment.GetEnvironmentVariable("TEST_PORT"));
        Assert.Equal("staging", Environment.GetEnvironmentVariable("TEST_ENV"));
        Assert.Equal("double-quoted", Environment.GetEnvironmentVariable("TEST_QUOTED"));
        Assert.Equal("single-quoted", Environment.GetEnvironmentVariable("TEST_SINGLE_QUOTED"));
        Assert.Equal("system-value", Environment.GetEnvironmentVariable("TEST_PRESERVED"));
        Assert.Equal("http://x/?a=b", Environment.GetEnvironmentVariable("TEST_URL"));
        // Definida e vazia é diferente de ausente: é o que desliga o prefixo de embedding.
        Assert.Equal("", Environment.GetEnvironmentVariable("TEST_EMPTY"));
    }

    // Sem aspas o espaço final do prefixo morreria e ele sairia colado no texto da vaga.
    [Fact]
    public void ParseEnv_keeps_trailing_space_inside_quotes()
    {
        AppConfig.ParseEnv(["TEST_DOC_PREFIX=\"search_document: \""]);
        Assert.Equal("search_document: ", Environment.GetEnvironmentVariable("TEST_DOC_PREFIX"));
    }
}
