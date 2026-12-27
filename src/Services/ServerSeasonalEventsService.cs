using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Resurgence.Services;

/// <summary>The signed-in player's seasonal events setting and the running event from the community server (<see cref="ServerAccountApi.Events"/>). Without an answer
/// there is no event and the player plays, so the normal pictures show.</summary>
public sealed class ServerSeasonalEventsService(HttpClient http, ServerCookie cookie, ILogger<ServerSeasonalEventsService> log) : ISeasonalEventsService
{
    static readonly SeasonalEvents None = new(true, null, []);
    static readonly TimeSpan PanelLifetime = TimeSpan.FromMinutes(1);

    // the panel asked last, for the player and the language it was asked for; a null answer (no event, or none) and a request that threw are asked again
    (string Key, DateTimeOffset At, Task<EventPanelData?> Panel)? lastPanel;

    public async Task<SeasonalEvents> GetAsync()
    {
        if (cookie.Value is null) return None;
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.Events);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerEvents>() is { } s) return new(s.Play || s.Locked, s.Event?.Name, s.Event?.Reserves ?? [], s.Event?.StartHours is { Length: > 0 } hours ? hours : null, s.Locked, s.Event?.Drawn);
            log.LogWarning("The server answered the seasonal events with {Status}: no event", (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer the seasonal events ({Reason}): no event", e.Message);
        }
        return None;
    }

    public Task<EventPanelData?> PanelAsync(bool fresh = false)
    {
        if (cookie.Value is null) return Task.FromResult<EventPanelData?>(null);
        var key = $"{cookie.Value}|{System.Globalization.CultureInfo.CurrentUICulture.Name}";
        if (!fresh && lastPanel is { } last && last.Key == key && DateTimeOffset.UtcNow - last.At < PanelLifetime && Keeps(last.Panel)) return last.Panel;
        var panel = ReadPanel();
        lastPanel = (key, DateTimeOffset.UtcNow, panel);
        return panel;
    }

    // a read still on its way or answered is kept; one answered with nothing or failed is asked again
    static bool Keeps(Task<EventPanelData?> read) => !read.IsCompleted || read.IsCompletedSuccessfully && read.Result is not null;

    static EventCompetition Competition(ServerEventCompetition c)
    {
        var format = CompetitionValue.Formatter(c.Metric, (c.Top ?? []).Select(t => t.Value).Concat(c.Own is { } own ? [own.Value] : []).Concat(c.Podium is { } podium ? [podium] : []));
        return new(c.Id, c.Name, c.State == "running", DateTimeOffset.FromUnixTimeSeconds(c.From), DateTimeOffset.FromUnixTimeSeconds(c.Until),
            c.Own is { } o ? new Standing(o.Rank, format(o.Value)) : null,
            [.. (c.Top ?? []).Select(t => new EventTop(t.Rank, t.Handle, Avatars.Slot(t.Avatar), format(t.Value)))],
            [.. (c.Prizes ?? []).Select(p => new EventPrize(p.Place, p.Em, p.Gm, p.Trophy))], c.Animal, c.Metric, c.Order ?? "highest", c.State == "ended", c.Podium is { } third ? format(third) : null);
    }

    async Task<EventPanelData?> ReadPanel()
    {
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.InLanguage(ServerAccountApi.EventPanel));
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerEventPanel>() is { Name: not null } p)
                return new(p.Name, p.Title ?? p.Name, DateTimeOffset.FromUnixTimeSeconds(p.Start), DateTimeOffset.FromUnixTimeSeconds(p.End),
                    [.. (p.Missions ?? []).Select(m => new EventMission(new(m.Id, m.Title, m.State, m.Desc ?? "", [.. m.Objectives.Select(o => new MissionObjective(o.Title, o.Done))], "", "", "", ""), m.Objectives.Count(o => o.Done), m.Rewards ?? []))],
                    [.. (p.Items ?? []).Select(i => new EventItem(i.Id, i.Name))],
                    p.Campaign, p.Banner ?? $"event-{p.Name}-banner", p.Background ?? $"event-{p.Name}-background", p.Presents,
                    [.. (p.Competitions ?? []).Concat(p.EndedCompetitions ?? []).Select(c => Competition(c))], p.Animals, p.Daily);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer the event panel ({Reason}): no panel", e.Message);
        }
        return null;
    }

    public async Task<Result> SetAsync(bool play)
    {
        if (cookie.Value is null) return Result.Fail("Events.Failed");
        try
        {
            using var request = cookie.Request(HttpMethod.Post, ServerAccountApi.Events);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create("play", play ? "1" : "0")]);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                lastPanel = null;  // opting in or out changes the panel
                return Result.Success;
            }
            log.LogWarning("The server refused the seasonal events setting ({Status})", (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer the seasonal events setting ({Reason})", e.Message);
        }
        return Result.Fail("Events.Failed");
    }
}
