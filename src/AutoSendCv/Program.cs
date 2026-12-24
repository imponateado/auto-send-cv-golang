using System.Globalization;
using AutoSendCv;
using AutoSendCv.Config;
using AutoSendCv.Domain;
using AutoSendCv.Handlers;
using AutoSendCv.Infra.Db;
using AutoSendCv.Infra.MultiLlm;
using AutoSendCv.Infra.Ollama;
using AutoSendCv.Infra.OpenAi;
using AutoSendCv.Infra.WhatsApp;
using AutoSendCv.Prompt;
using AutoSendCv.Services;

Log.Print("Starting API server initialization...");
var config = AppConfig.Load();

// db/ é ignorado pelo git: num clone novo ele não existe, e o SQLite não cria diretórios.
Directory.CreateDirectory("db");
var db = new Database("db/api.db");
var credentials = new CredentialsRepository(db);
var candidates = new CandidateRepository(db);

using var bridge = new WhatsAppBridge("db/whatsapp.db");
var whatsApp = new WhatsAppManager(bridge.CallAsync);
bridge.OnEvent = whatsApp.HandleEvent;

try
{
    MatchPrompt.EnsureMatchFile();
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException)
{
    Log.Print($"Warning: failed to create {MatchPrompt.MatchFile} (the default prompt will be used): {e.Message}");
}

static string Env(string key) => AppConfig.EnvOrDefault(key, "");
static OpenAiClient? LlmFromEnv(string prefix)
{
    if (Env(prefix + "_HOST") == "") return null;
    var temperature = double.TryParse(Env(prefix + "_TEMPERATURE"), CultureInfo.InvariantCulture, out var t) ? t : (double?)null;
    var timeout = int.TryParse(Env(prefix + "_TIMEOUT_SECONDS"), out var seconds) && seconds > 0 ? seconds : 120;
    return new OpenAiClient(new(Env(prefix + "_HOST"), Env(prefix + "_MODEL"), Env(prefix + "_KEY"), Env(prefix + "_VISION_MODEL"), temperature, timeout));
}
var primary = LlmFromEnv("OPENAI_API");
if (primary is null) Log.Print("ATENÇÃO: OPENAI_API_HOST não está no .env. O match e a leitura de imagens vão falhar.");
var llm = new FallbackLlmService(primary ?? new OpenAiClient(new("", "")), LlmFromEnv("OPENAI_FALLBACK_API"));

var orchestrator = new Orchestrator(llm, new OllamaClient(Env("OLLAMA_API_URL"), Env("OLLAMA_MODEL")),
    new VacancyStore(db), credentials, candidates, whatsApp);
var watcher = new GroupWatcher(new GroupWatchRepository(db), whatsApp, orchestrator, llm);
await watcher.BootstrapAsync(CancellationToken.None);

var app = WebApp.Build(args, $"http://*:{config.Port}", routes =>
{
    new ProcessorHandler(orchestrator).MapRoutes(routes);
    new CandidateHandler(candidates).MapRoutes(routes);
    new CredentialsHandler(credentials, whatsApp).MapRoutes(routes);
    new GroupWatchHandler(watcher).MapRoutes(routes);
    new OAuthHandler(credentials, config.OAuth).MapRoutes(routes);
    new PromptHandler().MapRoutes(routes);
});

// Sem a ponte o monitoramento para em silêncio: melhor cair e deixar isso visível.
bridge.OnCrash = () =>
{
    Log.Print("whatsapp-bridge encerrou inesperadamente. Parando o servidor.");
    Environment.ExitCode = 1;
    app.Lifetime.StopApplication();
};

Log.Print($"Server listening on port {config.Port} ({config.Env} mode)...");
await app.RunAsync();
Log.Print("Server stopped gracefully.");
