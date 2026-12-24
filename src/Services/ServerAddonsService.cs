using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Resurgence.Services;

/// <summary>The signed-in player's add-on switches on the community server (<see cref="ServerAccountApi.Addons"/>). Without an answer there are none, so no group shows
/// and the game starts without add-ons.</summary>
public sealed class ServerAddonsService(HttpClient http, ServerCookie cookie, ILogger<ServerAddonsService> log) : IAddonsService
{
    public async Task<IReadOnlyList<Addon>?> GetAsync()
    {
        if (cookie.Value is null) return null;
        try
        {
            using var request = cookie.Request(HttpMethod.Get, ServerAccountApi.Addons);
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;  // an older server: it has no add-ons
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<ServerAddons>() is { Addons: var addons })
                return addons is { Length: > 0 } ? addons : null;
            log.LogWarning("The server answered the add-ons with {Status}: none", (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning("The server did not answer the add-ons ({Reason}): none", e.Message);
        }
        return null;
    }

    public async Task<bool> SetAsync(string id, bool on)
    {
        if (cookie.Value is null) return false;
        try
        {
            using var request = cookie.Request(HttpMethod.Post, ServerAccountApi.Addons);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create("id", id), KeyValuePair.Create("on", on ? "1" : "0")]);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode) return true;
            log.LogWarning("The server refused the add-on setting ({Status})", (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("The server did not answer the add-on setting ({Reason})", e.Message);
        }
        return false;
    }
}
