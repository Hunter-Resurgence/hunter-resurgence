using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Resurgence.Services;

/// <summary>The signed-in player's own conversations on the community server (<see cref="ServerAccountApi.Messages"/>): the server's notices, the messages between friends and the restored ones of players who are
/// on the server. Opening a conversation marks it read on the server (<see cref="ServerAccountApi.MessagesRead"/>), as the game's read does. Without a session, or when the server does not answer, there
/// are none, a message cannot be sent, blocked or reported and nothing is marked read.</summary>
/// <param name="http">Base address is the server, <c>UseCookies</c> off.</param>
public sealed class ServerMessagesService(HttpClient http, ServerCookie cookie, ILogger<ServerMessagesService> log) : IMessagesService
{
    public event Action? Changed;

    public async Task<IReadOnlyList<Conversation>> ConversationsAsync() =>
        [.. (await GetAsync<ServerConversations>(ServerAccountApi.Messages))?.Conversations?.Select(c => new Conversation(c.Handle, c.Preview, When(c.Ts), c.Unread, Avatars.Slot(c.Avatar), c.Profile, c.Blocked, c.Key)) ?? []];

    public async Task<IReadOnlyList<Message>> ThreadAsync(string handle) =>
        [.. (await GetAsync<ServerThread>(ServerAccountApi.MessagesThread, $"?handle={Uri.EscapeDataString(handle)}"))?.Messages?.Select(m => new Message(m.Mine, m.Content, DateTime.UtcNow - When(m.Ts), m.Id)) ?? []];

    // the status bar reads the count again even when the server did not answer: it then still shows the dot
    public async Task MarkReadAsync(string handle)
    {
        if (cookie.Value is not null)
            try
            {
                using var request = cookie.Request(HttpMethod.Post, ServerAccountApi.MessagesRead);
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                request.Content = new FormUrlEncodedContent([KeyValuePair.Create("handle", handle)]);
                using var response = await http.SendAsync(request);
                if (!response.IsSuccessStatusCode) log.LogWarning("The server refused {Path} ({Status})", ServerAccountApi.MessagesRead, (int)response.StatusCode);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                log.LogWarning("The server did not answer {Path} ({Reason})", ServerAccountApi.MessagesRead, e.Message);
            }
        Changed?.Invoke();
    }

    /// <summary>The key of the text the page shows for each refusal of <see cref="ServerAccountApi.MessagesSend"/> (its body's <c>status</c>); any other is Msg.Failed.</summary>
    static readonly Dictionary<string, string> Refusals = new() { ["no_user"] = "Msg.NoUser", ["self"] = "Msg.Self", ["not_friend"] = "Msg.NotFriend", ["too_long"] = "Msg.TooLong", ["rate_limited"] = "Msg.Rate" };

    sealed record Refusal(string? Status);

    public Task<Result> SendAsync(string handle, string text) => PostAsync(ServerAccountApi.MessagesSend, ("handle", handle), ("text", text));

    public Task<Result> BlockAsync(string handle, bool on) => PostAsync(ServerAccountApi.MessagesBlock, ("handle", handle), ("on", on ? "1" : "0"));

    public Task<Result> ReportAsync(long id, string? reason)
    {
        var message = ("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return reason is null ? PostAsync(ServerAccountApi.MessagesReport, message) : PostAsync(ServerAccountApi.MessagesReport, message, ("reason", reason));
    }

    /// <param name="form">Holds the player's input: sent, never logged.</param>
    async Task<Result> PostAsync(string path, params (string, string)[] form)
    {
        if (cookie.Value is not { } sent) return Result.Fail("Msg.Failed");
        try
        {
            using var request = cookie.Request(HttpMethod.Post, path, sent);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Item1, f.Item2)));
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return Result.Success;
            log.LogWarning("The server refused {Path} ({Status})", path, (int)response.StatusCode);
            cookie.Refused(response, sent);
            var refusal = await response.Content.ReadFromJsonAsync<Refusal>();
            return Result.Fail(refusal?.Status is { } why && Refusals.TryGetValue(why, out var key) ? key : "Msg.Failed");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", path, e.Message);
            return Result.Fail("Msg.Failed");
        }
    }

    static DateTime When(long ts) => DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(ts, 0, 253402300799)).UtcDateTime;

    /// <param name="query">Holds the player's input: sent, never logged.</param>
    async Task<T?> GetAsync<T>(string endpoint, string query = "") where T : class
    {
        if (cookie.Value is null) return null;
        try
        {
            using var request = cookie.Request(HttpMethod.Get, endpoint + query);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<T>();
            log.LogWarning("The server answered {Path} with {Status}: no messages", endpoint, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason}): no messages", endpoint, e.Message);
        }
        return null;
    }
}
