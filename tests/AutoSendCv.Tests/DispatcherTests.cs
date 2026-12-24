using System.Collections.Concurrent;
using System.Diagnostics;
using AutoSendCv.Services;

namespace AutoSendCv.Tests;

public class DispatcherTests
{
    private static Func<TimeSpan> NoDelay => () => TimeSpan.Zero;

    [Fact]
    public async Task Spaces_sends_within_a_channel()
    {
        var times = new List<long>();
        var d = new Dispatcher((_, _) => { times.Add(Stopwatch.GetTimestamp()); return Task.CompletedTask; }, () => TimeSpan.FromMilliseconds(40));
        for (var i = 0; i < 3; i++) d.Enqueue(new() { Channel = Dispatcher.WhatsApp });
        await d.StopAsync();

        Assert.Equal(3, times.Count);
        for (var i = 1; i < 3; i++) Assert.True(Stopwatch.GetElapsedTime(times[i - 1], times[i]).TotalMilliseconds >= 35);
    }

    [Fact]
    public async Task Channels_do_not_block_each_other()
    {
        var emailDone = new TaskCompletionSource();
        // O WhatsApp só anda depois do e-mail: numa fila única isto travaria.
        var d = new Dispatcher((job, _) =>
        {
            if (job.Channel == Dispatcher.WhatsApp) return emailDone.Task;
            emailDone.SetResult();
            return Task.CompletedTask;
        }, NoDelay);
        d.Enqueue(new() { Channel = Dispatcher.WhatsApp });
        d.Enqueue(new() { Channel = Dispatcher.Email });
        await emailDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await d.StopAsync();
    }

    [Fact]
    public async Task Reports_results_survives_failures_and_logs_outcomes()
    {
        using var dir = new TempDir();
        var log = dir.File("log.txt");
        var statuses = new ConcurrentQueue<string>();
        var attempt = 0;
        var d = new Dispatcher((_, _) => ++attempt == 1 ? throw new Exception("recrutador recusou") : Task.CompletedTask, NoDelay);
        d.Enqueue(new() { Channel = Dispatcher.Email, Target = "a@x.com", VacancyId = "vac_falha", LogFile = log, OnResult = statuses.Enqueue });
        d.Enqueue(new() { Channel = Dispatcher.Email, Target = "b@x.com", VacancyId = "vac_ok", LogFile = log, OnResult = statuses.Enqueue });
        d.Enqueue(new() { Channel = Dispatcher.Email }); // sem LogFile nem OnResult não explode
        await d.StopAsync();

        Assert.Equal(["Erro no envio: recrutador recusou", "Sucesso (enviado)"], statuses);
        var content = File.ReadAllText(log);
        Assert.All(["vac_falha", "a@x.com", "recrutador recusou", "vac_ok", "b@x.com", "Sucesso (enviado)"], s => Assert.Contains(s, content));
    }

    [Fact]
    public async Task Rejects_unknown_channel_and_full_queue()
    {
        var release = new TaskCompletionSource();
        var d = new Dispatcher((_, _) => release.Task, NoDelay);
        Assert.Throws<InvalidOperationException>(() => d.Enqueue(new() { Channel = "pombo-correio" }));
        Assert.Throws<InvalidOperationException>(() => { for (var i = 0; i < 300; i++) d.Enqueue(new() { Channel = Dispatcher.Email }); });
        release.SetResult();
        await d.StopAsync();
    }

    [Fact]
    public void Send_delay_stays_in_range()
    {
        for (var i = 0; i < 200; i++) Assert.InRange(Dispatcher.SendDelay().TotalSeconds, 20, 40);
    }
}
