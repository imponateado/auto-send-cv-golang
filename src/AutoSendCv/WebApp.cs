using AutoSendCv.Handlers;
using Microsoft.Extensions.FileProviders;

namespace AutoSendCv;

public static class WebApp
{
    /// <summary>Monta o servidor HTTP: middlewares, painel embutido, Swagger e as rotas de <paramref name="mapRoutes"/>.</summary>
    public static WebApplication Build(string[] args, string url, Action<IEndpointRouteBuilder> mapRoutes, Action<IWebHostBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.UseUrls(url);
        configure?.Invoke(builder.WebHost);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddOpenApi();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));
        // Corpo ilegível vira exceção, que o RecoveryMiddleware responde como JSON de erro.
        builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = Json.Options.PropertyNamingPolicy;
            o.SerializerOptions.Encoder = Json.Options.Encoder;
        });

        var app = builder.Build();
        app.Use(Http.CorsMiddleware);
        app.Use(Http.LoggingMiddleware);
        app.Use(Http.RecoveryMiddleware);
        app.Use(Http.AssumeJsonMiddleware);
        app.UseFileServer(new FileServerOptions { FileProvider = new EmbeddedFileProvider(typeof(WebApp).Assembly, "frontend") });
        app.UseSwaggerUI(o =>
        {
            o.RoutePrefix = "swagger";
            o.SwaggerEndpoint("/swagger/doc.json", "AutoSendCv");
        });
        // Explícito para vir depois do AssumeJsonMiddleware: a escolha da rota já olha o Content-Type.
        app.UseRouting();
        app.MapOpenApi("/swagger/doc.json");
        mapRoutes(app);
        return app;
    }
}
