using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Resurgence.Services;

/// <summary>The player's backup and data on the community server behind the same domain, for the browser whose cookie <see cref="ServerCookie"/> holds.</summary>
/// <param name="http">Base address is the server, <c>UseCookies</c> off, and a timeout long enough for an upload (the sign-in's is 5 s).</param>
public sealed class ServerRestoreService(HttpClient http, ServerCookie cookie, ILogger<ServerRestoreService> log) : IRestoreService
{
    sealed record StatusJson(long? RestoredUserId, KeptZip[]? Review, RestoreDecision[]? Decisions, bool? Room);

    sealed record ResultJson(string? Status, string? Message, string? Report, string? Id);

    HttpRequestMessage Request(HttpMethod method, string path) => Request(method, path, cookie.Value);

    HttpRequestMessage Request(HttpMethod method, string path, string? session)
    {
        var request = cookie.Request(method, path, session);
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        return request;
    }

    public async Task<RestoreStatus?> StatusAsync()
    {
        if (cookie.Value is null) return null;
        try
        {
            using var request = Request(HttpMethod.Get, ServerAccountApi.Restore);
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;
            var json = await response.Content.ReadFromJsonAsync<StatusJson>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return json is null ? null : new RestoreStatus(json.RestoredUserId, json.Review ?? [], json.Decisions ?? [], json.Room ?? true);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", ServerAccountApi.Restore, e.Message);
            return null;
        }
    }

    /// <summary>The zip in parts of <see cref="ServerAccountApi.PartBytes"/>, each request under a proxy's limit: start, the parts in order, finish. Each part is
    /// streamed from the browser's file as it comes, never held whole. <paramref name="progress"/> gets the bytes sent as each chunk goes out.</summary>
    // The zip reaches the website over its circuit's SignalR connection in small messages (Blazor's InputFile), so no request body of the website carries it,
    // and it goes on in parts: neither hop meets a proxy's 100 MB request limit.
    public async Task<RestoreResult> UploadAsync(Stream zip, long length, IProgress<long>? progress = null)
    {
        if (cookie.Value is null) return new("signed_out", "Sign in first.");
        try
        {
            var (started, id) = await PostAsync(ServerAccountApi.Restore + "/start", null);
            if (started.Status != "started" || id is not { Length: > 0 }) return started;
            for (var (part, sent) = (0, 0L); sent < length; part++, sent += ServerAccountApi.PartBytes)
            {
                var (received, _) = await PostAsync($"{ServerAccountApi.Restore}/{id}/{part}", new Part(zip, Math.Min(ServerAccountApi.PartBytes, length - sent), n => progress?.Report(sent + n)));
                if (received.Status != "received") return received;
            }
            return (await PostAsync($"{ServerAccountApi.Restore}/{id}/finish", null)).Result;
        }
        // TimeoutException: the browser stopped sending the file (the page closed or stalled), which Blazor's file stream reports as one
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or TimeoutException)
        {
            log.LogWarning("The server did not take the upload ({Reason})", e.Message);
            return new("unavailable", "The server did not answer.");
        }
    }

    async Task<(RestoreResult Result, string? Id)> PostAsync(string path, HttpContent? content, string type = "application/zip")
    {
        using var request = Request(HttpMethod.Post, path);
        request.Content = content;
        if (content is not null) content.Headers.ContentType = new(type);
        using var response = await http.SendAsync(request);
        ResultJson? json = null;
        try { json = await response.Content.ReadFromJsonAsync<ResultJson>(new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException) { }  // the server's own limits answer without JSON
        if (json?.Status is { Length: > 0 } status) return (new(status, json.Message ?? "", json.Report), json.Id);
        return (response.StatusCode switch
        {
            HttpStatusCode.RequestEntityTooLarge => new("too_large", "This file is too large."),
            HttpStatusCode.TooManyRequests => new("busy", "Try again in a minute."),
            HttpStatusCode.Unauthorized => new("signed_out", "Sign in first."),
            _ => new("unavailable", "The server did not answer."),
        }, null);
    }

    /// <summary>The next <paramref name="length"/> bytes of the zip as one request's body.</summary>
    sealed class Part(Stream zip, long length, Action<long> wrote) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var buf = new byte[81920];
            for (var left = length; left > 0;)
            {
                var n = await zip.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)));
                if (n == 0) throw new IOException("the file ended before its size");
                await stream.WriteAsync(buf.AsMemory(0, n));
                left -= n;
                wrote(length - left);
            }
        }

        protected override bool TryComputeLength(out long size)
        {
            size = length;
            return true;
        }
    }

    public async Task<RestoreResult> UploadShotAsync(string name, Stream picture, long length)
    {
        if (cookie.Value is null) return new("signed_out", "Sign in first.");
        try
        {
            return (await PostAsync($"{ServerAccountApi.Shots}?name={Uri.EscapeDataString(name)}", new Part(picture, length, _ => { }), "image/jpeg")).Result;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            log.LogWarning("The server did not take the trophy shot ({Reason})", e.Message);
            return new("unavailable", "The server did not answer.");
        }
    }

    public async Task<bool> DeleteAsync()
    {
        if (cookie.Value is not { } sent) return false;
        try
        {
            using var request = Request(HttpMethod.Post, ServerAccountApi.Delete, sent);
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create("confirm", "delete")]);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) cookie.Drop(sent, "the account was deleted");
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", ServerAccountApi.Delete, e.Message);
            return false;
        }
    }

    public async Task<ArchiveStatus?> ArchiveStatusAsync()
    {
        if (cookie.Value is null) return null;
        try
        {
            using var request = Request(HttpMethod.Get, ServerAccountApi.Archive);
            using var response = await http.SendAsync(request);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<ArchiveStatus>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", ServerAccountApi.Archive, e.Message);
            return null;
        }
    }

    public async Task<ArchiveFind> FindArchivedAsync(string name)
    {
        try
        {
            using var request = Request(HttpMethod.Get, ServerAccountApi.Archive + "?name=" + Uri.EscapeDataString(name));
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) return new("limit");
            if (!response.IsSuccessStatusCode) return new("unavailable");
            return (await response.Content.ReadFromJsonAsync<ArchiveFindJson>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))?.ToFind() ?? new("unavailable");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", ServerAccountApi.Archive, e.Message);
            return new("unavailable");
        }
    }

    public async Task<RestoreResult> ClaimArchivedAsync(string oldName, bool useOldName)
    {
        try
        {
            using var request = Request(HttpMethod.Post, ServerAccountApi.InLanguage(ServerAccountApi.Archive + "/claim"));
            // the card's warning is the player's confirmation
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create("name", oldName), KeyValuePair.Create("old_name", useOldName ? "1" : "0"), KeyValuePair.Create("confirm", "overwrite")]);
            using var response = await http.SendAsync(request);
            ResultJson? json = null;
            try { json = await response.Content.ReadFromJsonAsync<ResultJson>(new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
            catch (JsonException) { }
            if (json?.Status is { Length: > 0 } status) return new(status, json.Message ?? "");
            return response.StatusCode == HttpStatusCode.Unauthorized ? new("signed_out", "Sign in first.") : new("unavailable", "The server did not answer.");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer {Path} ({Reason})", ServerAccountApi.Archive, e.Message);
            return new("unavailable", "The server did not answer.");
        }
    }
}
