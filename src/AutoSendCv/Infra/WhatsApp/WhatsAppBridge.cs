using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace AutoSendCv.Infra.WhatsApp;

/// <summary>Assinatura de <see cref="WhatsAppBridge.CallAsync"/>, para o manager ser testável sem o processo.</summary>
public delegate Task<JsonElement> BridgeCall(object request, CancellationToken ct);

/// <summary>
/// Processo whatsapp-bridge (Go + whatsmeow), que fala o protocolo do WhatsApp. Um JSON por linha em cada
/// direção; o contrato está no topo de whatsapp-bridge/main.go.
/// </summary>
public sealed class WhatsAppBridge : IDisposable
{
    private readonly Process _process;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private long _lastId;
    private volatile bool _exited;
    private volatile bool _disposed;

    /// <summary>Recebe os eventos, um por vez e em ordem. Roda no laço de leitura: não pode esperar uma chamada à ponte.</summary>
    public Action<JsonElement>? OnEvent { get; set; }

    /// <summary>A ponte morreu sem ter sido encerrada por <see cref="Dispose"/>.</summary>
    public Action? OnCrash { get; set; }

    public WhatsAppBridge(string dbPath)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "whatsapp-bridge.exe" : "whatsapp-bridge");
        _process = Process.Start(new ProcessStartInfo(exe, [dbPath])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            // Sem BOM: ele seria um JSON inválido para o decoder do outro lado.
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        }) ?? throw new InvalidOperationException($"não foi possível iniciar {exe}");
        _ = Task.Run(ReadLoopAsync);
    }

    /// <summary>
    /// Faz um pedido e espera a resposta. Cancelar avisa a ponte, para um envio que estourou o prazo não
    /// sair depois de ter sido registrado como erro.
    /// </summary>
    public async Task<JsonElement> CallAsync(object request, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _lastId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            if (_exited) throw new InvalidOperationException("whatsapp-bridge não está rodando");
            var json = JsonSerializer.SerializeToNode(request, Json.Options)!.AsObject();
            json["id"] = id;
            await WriteAsync(json.ToJsonString(Json.Options), ct);
            return await completion.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (!_exited)
        {
            await WriteAsync($$"""{"method":"cancel","id":{{id}}}""", CancellationToken.None);
            throw;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task WriteAsync(string line, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            // Sem o ct: uma linha pela metade corromperia o protocolo para todos os pedidos seguintes.
            await _process.StandardInput.WriteLineAsync(line);
            await _process.StandardInput.FlushAsync(CancellationToken.None);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var message = document.RootElement.Clone();
                if (message.TryGetProperty("event", out _))
                {
                    try
                    {
                        OnEvent?.Invoke(message);
                    }
                    catch (Exception e)
                    {
                        Log.Print($"[WhatsApp] Falha ao tratar evento da ponte: {e}");
                    }
                    continue;
                }

                if (!_pending.TryGetValue(message.GetProperty("id").GetInt64(), out var completion)) continue; // cancelado
                if (message.TryGetProperty("error", out var error))
                    completion.TrySetException(new InvalidOperationException(error.GetString()));
                else
                    completion.TrySetResult(message.GetProperty("result"));
            }
        }
        catch (Exception e)
        {
            Log.Print($"[WhatsApp] Falha ao ler da ponte: {e.Message}");
        }

        _exited = true;
        foreach (var completion in _pending.Values)
            completion.TrySetException(new InvalidOperationException("whatsapp-bridge encerrou"));
        if (!_disposed) OnCrash?.Invoke();
    }

    /// <summary>Fechar o stdin é o pedido de encerramento da ponte.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _process.StandardInput.Close();
        }
        catch (IOException)
        {
            // A ponte já tinha morrido.
        }
        if (!_process.WaitForExit(TimeSpan.FromSeconds(5))) _process.Kill();
        _process.Dispose();
    }
}
