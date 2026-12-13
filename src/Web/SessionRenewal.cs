using Resurgence.Services;

namespace Resurgence.Web;

/// <summary>Keeps the browser's sign-in cookie for as long as the player comes back (#1761). The community server ends a session 30 days after its last use (sliding), but a browser drops a cookie at the end of the age it was set with, from the sign-in: a visitor of
/// every day would be signed out when that age ends. A page the player's browser asks for carries the cookie, so the answer sets it again with the same value and the same age, but only when the server named the account for that very value while the page was
/// rendered (<see cref="ServerCookie.Confirmed"/>): a revoked, expired or made-up value, a page that asked nothing, or a read that failed or ended after the answer started is never set again.</summary>
public static class SessionRenewal
{
    /// <summary>The age the server gives the cookie when it signs in (the browser keeps it this long after the last page).</summary>
    public static readonly TimeSpan Age = TimeSpan.FromDays(400);

    /// <summary>Whether the page request is one a browser makes for a document and carries a well-formed session cookie (64 hex characters).</summary>
    public static bool Wants(HttpContext ctx) =>
        (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) && ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)
        && ctx.Request.Cookies[ServerSessionApi.Cookie] is { Length: 64 } value && value.All(Uri.IsHexDigit);

    /// <summary>Sets the cookie again in the response (as the server sets it at sign-in) when the server confirmed it for this request, unless the response is an error or already sets or clears it.</summary>
    public static void Renew(HttpContext ctx)
    {
        if (!Wants(ctx) || ctx.Response.StatusCode >= 400 || ctx.RequestServices.GetService<ServerCookie>()?.Confirmed != ctx.Request.Cookies[ServerSessionApi.Cookie]
            || ctx.Response.Headers.SetCookie.Any(c => c?.StartsWith(ServerSessionApi.Cookie + "=", StringComparison.Ordinal) == true)) return;
        ctx.Response.Cookies.Append(ServerSessionApi.Cookie, ctx.Request.Cookies[ServerSessionApi.Cookie]!, new CookieOptions { Path = "/", MaxAge = Age, HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax });
    }
}
