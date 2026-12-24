namespace AutoSendCv.Config;

public record OAuthClient(string ClientId, string ClientSecret);

public record OAuthConfig(string BaseUrl, OAuthClient Google, OAuthClient Microsoft);

public record AppConfig(string Port, string Env, OAuthConfig OAuth)
{
    /// <summary>
    /// Lê o <c>.env</c> local (sem sobrescrever variáveis já definidas no shell) e monta a
    /// configuração do servidor e dos aplicativos OAuth.
    /// </summary>
    public static AppConfig Load()
    {
        if (File.Exists(".env")) ParseEnv(File.ReadLines(".env"));

        var port = EnvOrDefault("PORT", "8080");
        return new AppConfig(port, EnvOrDefault("APP_ENV", "development"), new OAuthConfig(
            EnvOrDefault("OAUTH_BASE_URL", "http://localhost:" + port),
            new OAuthClient(EnvOrDefault("GOOGLE_CLIENT_ID", ""), EnvOrDefault("GOOGLE_CLIENT_SECRET", "")),
            new OAuthClient(EnvOrDefault("MICROSOFT_CLIENT_ID", ""), EnvOrDefault("MICROSOFT_CLIENT_SECRET", ""))));
    }

    /// <summary>Valor da variável, ou <paramref name="fallback"/> se ausente ou vazia.</summary>
    public static string EnvOrDefault(string key, string fallback) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : fallback;

    /// <summary>Define as variáveis das linhas KEY=VALUE que ainda não têm valor no ambiente.</summary>
    public static void ParseEnv(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (line.StartsWith('#') || eq <= 0) continue;

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            // As aspas preservam espaço no fim, de que os prefixos de embedding dependem.
            if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0])
                value = value[1..^1];

            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                Environment.SetEnvironmentVariable(key, value);
        }
    }
}
