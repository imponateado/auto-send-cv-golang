using AutoSendCv.Domain;
using AutoSendCv.Services;

namespace AutoSendCv.Handlers;

public class GroupWatchHandler(GroupWatcher watcher)
{
    private const string PhoneRequired = "Query parameter 'phone' is required";

    public record SetWatchedGroupsRequest(List<GroupInfo>? Groups);

    public record FlushResponse(int ItemsProcessed, string Status = "success");

    public void MapRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/whatsapp/groups").WithTags("Grupos");
        group.MapGet("", ListGroups).WithSummary("Lista os grupos de que o número é membro").Produces<List<GroupInfo>>();
        group.MapGet("/watched", GetWatchedGroups).WithSummary("Lista os grupos monitorados").Produces<List<WatchedGroup>>();
        group.MapPut("/watched", SetWatchedGroups).WithSummary("Substitui o conjunto de grupos monitorados").Produces<MessageResponse>();
        group.MapDelete("/watched", UnwatchAllGroups).WithSummary("Para de monitorar todos os grupos do número").Produces<MessageResponse>();
        group.MapGet("/watched-phones", ListWatchedPhones).WithSummary("Lista os números com grupo monitorado").Produces<List<string>>();
        group.MapPost("/flush", FlushNow).WithSummary("Processa imediatamente as mensagens pendentes").Produces<FlushResponse>();
        group.MapGet("/status", Status).WithSummary("Pendências e resultado do último flush").Produces<FlushStatus>();
    }

    private async Task<IResult> ListGroups(string? phone, CancellationToken ct) =>
        string.IsNullOrEmpty(phone)
            ? Http.Error(400, PhoneRequired)
            : await Http.TryAsync("Failed to list groups", async () => Results.Ok(await watcher.ListJoinedGroupsAsync(phone, ct)));

    private IResult GetWatchedGroups(string? phone) =>
        string.IsNullOrEmpty(phone)
            ? Http.Error(400, PhoneRequired)
            : Http.Try("Failed to get watched groups", () => Results.Ok(watcher.GetWatchedGroups(phone)));

    private IResult ListWatchedPhones() => Http.Try("Failed to list watched phones", () => Results.Ok(watcher.ListWatchedPhones()));

    private async Task<IResult> SetWatchedGroups(string? phone, SetWatchedGroupsRequest request, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(phone)) return Http.Error(400, PhoneRequired);
        return await Http.TryAsync("Failed to set watched groups", async () =>
        {
            await watcher.SetWatchedGroupsAsync(phone, request.Groups ?? [], ct);
            return Http.Success("Watched groups updated successfully");
        });
    }

    private async Task<IResult> UnwatchAllGroups(string? phone, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(phone)) return Http.Error(400, PhoneRequired);
        return await Http.TryAsync("Failed to unwatch groups", async () =>
        {
            await watcher.SetWatchedGroupsAsync(phone, [], ct);
            return Http.Success("All watched groups removed successfully");
        });
    }

    private Task<IResult> FlushNow(CancellationToken ct) =>
        Http.TryAsync("Failed to flush buffer", async () => Results.Ok(new FlushResponse(await watcher.FlushNowAsync(ct))));

    private IResult Status() => Results.Ok(watcher.Status());
}
