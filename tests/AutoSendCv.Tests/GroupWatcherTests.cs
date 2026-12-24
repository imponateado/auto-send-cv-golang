using AutoSendCv.Domain;
using AutoSendCv.Infra.Db;
using AutoSendCv.Services;

namespace AutoSendCv.Tests;

public class GroupWatcherTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly Database _db;
    private readonly FakeOrchestrator _orchestrator = new();

    public GroupWatcherTests() => _db = _dir.Db();
    public void Dispose() => _dir.Dispose();

    private GroupWatcher Create(ILlmService? llm = null) => new(new GroupWatchRepository(_db), null!, _orchestrator, llm);

    private static BufferedMessage Message(string id, string text = "vaga", byte[]? image = null) =>
        new() { MessageId = id, Phone = "p", Text = text, Image = image, ImageMime = "image/jpeg", ReceivedAt = DateTimeOffset.Now };

    private List<string> Archived() => _db.Query("SELECT text FROM group_message_buffer ORDER BY message_id;", r => r.GetString(0));

    [Fact]
    public async Task Debounce_flushes_once_after_silence()
    {
        var watcher = Create();
        watcher.DebounceDelay = TimeSpan.FromMilliseconds(300);
        watcher.OnMessage(Message("1"));
        await Task.Delay(180);
        watcher.OnMessage(Message("2")); // reinicia a contagem
        await Task.Delay(180);
        Assert.Equal(0, _orchestrator.Calls);
        await TestData.WaitForAsync(() => _orchestrator.Calls == 1 && watcher.Status().PendingCount == 0, "o flush automático não rodou");
        Assert.Equal(["vaga", "vaga"], Archived());
    }

    [Fact]
    public async Task Vacancies_are_cleared_once_per_day()
    {
        var watcher = Create();
        for (var i = 0; i < 2; i++)
        {
            watcher.OnMessage(Message(i.ToString()));
            await watcher.FlushNowAsync(default);
        }
        Assert.Equal(1, _orchestrator.Clears);
    }

    // Arquivar sem ter virado vaga perderia a mensagem: não há mais fila no disco.
    [Fact]
    public async Task Failed_populate_keeps_messages_for_retry()
    {
        var watcher = Create();
        watcher.OnMessage(Message("1"));
        _orchestrator.PopulateError = new Exception("ollama fora do ar");
        await Assert.ThrowsAsync<Exception>(() => watcher.FlushNowAsync(default));
        Assert.Empty(Archived());
        Assert.Equal((1, "ollama fora do ar"), (watcher.Status().PendingCount, watcher.Status().LastError));

        _orchestrator.PopulateError = null;
        Assert.Equal(1, await watcher.FlushNowAsync(default));
        Assert.Single(Archived());
        Assert.Equal((0, 1, null), (watcher.Status().PendingCount, watcher.Status().LastCount, watcher.Status().LastError));
    }

    [Fact]
    public void Redelivered_message_is_ignored()
    {
        var watcher = Create();
        watcher.OnMessage(Message("1"));
        watcher.OnMessage(Message("1"));
        Assert.Equal(1, watcher.Status().PendingCount);
    }

    [Fact]
    public async Task Ocr_text_is_archived_with_the_caption()
    {
        var watcher = Create(new FakeLlm { Extract = _ => "VAGA: Dev Go" });
        watcher.OnMessage(Message("1", "legenda", [0xFF, 0xD8]));
        await watcher.FlushNowAsync(default);
        Assert.Equal(["legenda\nVAGA: Dev Go"], Archived());
    }

    [Fact]
    public async Task Ocr_failure_falls_back_to_the_caption()
    {
        var watcher = Create(new FakeLlm { Extract = _ => throw new Exception("429 rate limit") });
        watcher.OnMessage(Message("1", "legenda", [0xFF, 0xD8]));
        watcher.OnMessage(Message("2", "vaga em texto"));
        await watcher.FlushNowAsync(default);
        Assert.Equal(["legenda", "vaga em texto"], Archived());
    }

    [Fact]
    public async Task Auto_match_runs_only_with_new_vacancies()
    {
        var watcher = Create();
        Assert.Equal(0, await watcher.FlushNowAsync(default));
        await Task.Delay(50);
        Assert.Equal(0, _orchestrator.AutoMatches);

        watcher.OnMessage(Message("1"));
        Assert.Equal(1, await watcher.FlushNowAsync(default));
        await TestData.WaitForAsync(() => _orchestrator.AutoMatches == 1, "o match automático não rodou");
    }

    [Theory]
    [InlineData("10m", 600.0)]
    [InlineData("30s", 30.0)]
    [InlineData("1h30m", 5400.0)]
    [InlineData("1.5h", 5400.0)]
    [InlineData("500ms", 0.5)]
    [InlineData("10", null)]
    [InlineData("0s", null)]
    [InlineData("-5m", null)]
    [InlineData("abc", null)]
    [InlineData("99999h", null)]
    public void Parses_go_durations(string raw, double? seconds) => Assert.Equal(seconds, GroupWatcher.ParseDuration(raw)?.TotalSeconds);
}
