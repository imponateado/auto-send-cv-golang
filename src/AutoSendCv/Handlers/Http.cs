using System.Diagnostics;

namespace AutoSendCv.Handlers;

public record ErrorResponse(string Error, string Status = "error");

public record MessageResponse(string Message, string Status = "success");

public static class Http
{
    public static IResult Error(int code, string message) => Results.Json(new ErrorResponse(message), statusCode: code);

    public static IResult Success(string message) => Results.Ok(new MessageResponse(message));

    /// <summary>Roda o handler; uma exceção vira <paramref name="code"/> com a mensagem "prefixo: erro".</summary>
    public static async Task<IResult> TryAsync(string failure, Func<Task<IResult>> run, int code = 500)
    {
        try
        {
            return await run();
        }
        catch (Exception e)
        {
            return Error(code, failure == "" ? e.Message : $"{failure}: {e.Message}");
        }
    }

    public static IResult Try(string failure, Func<IResult> run, int code = 500) =>
        TryAsync(failure, () => Task.FromResult(run()), code).GetAwaiter().GetResult();

    /// <summary>CORS liberado e 204 em todo preflight, para quem serve o front de outra origem.</summary>
    public static async Task CorsMiddleware(HttpContext context, RequestDelegate next)
    {
        context.Response.Headers.AccessControlAllowOrigin = "*";
        context.Response.Headers.AccessControlAllowMethods = "GET, POST, PUT, DELETE, OPTIONS";
        context.Response.Headers.AccessControlAllowHeaders = "Content-Type";
        if (HttpMethods.IsOptions(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        await next(context);
    }

    public static async Task LoggingMiddleware(HttpContext context, RequestDelegate next)
    {
        var clock = Stopwatch.StartNew();
        await next(context);
        Log.Print($"[HTTP] {context.Request.Method} {context.Request.Path} - Status: {context.Response.StatusCode} - Duration: {clock.ElapsedMilliseconds}ms - IP: {context.Connection.RemoteIpAddress}");
    }

    /// <summary>
    /// Exceção não tratada vira JSON de erro: 400 quando o corpo da requisição não pôde ser lido, 500 no resto.
    /// </summary>
    public static async Task RecoveryMiddleware(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (BadHttpRequestException e) when (!context.Response.HasStarted)
        {
            await Error(e.StatusCode, "Invalid JSON payload: " + (e.InnerException ?? e).Message).ExecuteAsync(context);
        }
        catch (Exception e) when (!context.Response.HasStarted)
        {
            Log.Print($"[UNHANDLED] {e}");
            await Error(500, "Internal Server Error").ExecuteAsync(context);
        }
    }

    /// <summary>
    /// A versão em Go lia o corpo como JSON sem olhar o Content-Type; sem isto um curl sem o cabeçalho
    /// receberia 415.
    /// </summary>
    public static Task AssumeJsonMiddleware(HttpContext context, RequestDelegate next)
    {
        if (!context.Request.HasJsonContentType()) context.Request.ContentType = "application/json";
        return next(context);
    }
}
