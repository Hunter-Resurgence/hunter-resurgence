// Error tracking for the server and the website: Sentry, or a service that takes its events (GlitchTip). Off unless a DSN is set, and then the SDK is never started.
// Compiled into both apps (server/Server/Server.csproj and src/Web/Resurgence.Web.csproj link this file): what leaves either process is decided here.
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.RegularExpressions;
using Sentry;
using Sentry.AspNetCore;
using Sentry.Extensibility;

namespace Resurgence;

public static class ErrorReports
{
    public const string DefaultEnvironment = "production";

    /// <summary>The request headers an event never carries: the session (the website's cookie, the game's `X-Hun-Session`), credentials, the client's address and network in any proxy's words
    /// (`X-Client-ASN`: the client's autonomous system), the page it came from (its query may hold a token), and the browser's type and language (`User-Agent`, `Accept-Language`).
    /// Every `CF-` header (Cloudflare: the visitor's address and country), `X-Game-` header (the game host's forwarder), `X-Web-` header (the website's forward of its visitor's browser)
    /// and `Sec-CH-` header (client hints: the browser's brand, version and platform) goes too.</summary>
    static readonly string[] DroppedHeaders = ["Cookie", "Authorization", "X-Hun-Session", "X-Forwarded-For", "Forwarded", "X-Real-IP", "X-Client-ASN", "Referer", "User-Agent", "Accept-Language"];
    static readonly string[] DroppedPrefixes = ["CF-", "X-Game-", "X-Web-", "Sec-CH-"];

    // an IPv4 address, or hex groups with two colons or more (an IPv6 candidate, perhaps ending in an IPv4 address), with an optional zone and /prefix: IPAddress.TryParse decides.
    // Not inside a longer word or number, and not the first four parts of a longer dotted version. An IPv4 address may follow a colon (`peer:203.0.113.9`), not a product's slash or a version's
    // equals sign (`Chrome/144.0.0.0`, `Version=10.0.0.0`); an IPv6 one never starts inside another's colons
    static readonly Regex Address = new(@"(?:(?<![\w.]|[A-Za-z]/|[Vv]ersion=)\d{1,3}(?:\.\d{1,3}){3}|(?<![\w.:])[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?:\d{1,3}(?:\.\d{1,3}){3})?)(?:%\w+)?(?:/\d{1,3})?(?!\w|\.\d)",
        RegexOptions.CultureInvariant);
    static readonly Regex SteamId = new(@"(?<!\d)7656(?:119|120)\d{10}(?!\d)", RegexOptions.CultureInvariant);

    // an event's name of a request: the method and the matched route template, or the path where no endpoint matched
    static readonly Regex RequestName = new(@"^([A-Z]+) (/.*)$", RegexOptions.CultureInvariant);
    // a route template's parameter, with its constraint, default or optional mark: its name alone
    static readonly Regex Parameter = new(@"\{(\**\w*)[^}]*\}", RegexOptions.CultureInvariant);
    // the paths whose second segment is a person's handle or a secret code where no template stands for it (the server's hand-routed game hosts, a request no endpoint matched):
    // the server's `/user/<handle>/...`, `/hunters/<handle>/...` and `/auth/link/<code>` (the launcher's sign-in link), the website's `/profile/<handle>`, `/messages/<handle>`,
    // `/new-message/<handle>` and `/join/<referral code>`
    static readonly Regex Identifying = new(@"^/(?:(?<handle>user|hunters|profile|messages|new-message)|(?<code>auth/link|join))/(?!\{)[^/]+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The DSN of the setting <paramref name="setting"/> (`sentry_dsn`, `SENTRY_DSN`): `https://&lt;key&gt;@&lt;host&gt;/&lt;project id&gt;`, https only (the reports name accounts). A DSN of another form is an
    /// <see cref="InvalidDataException"/> that names the setting and never quotes the DSN.</summary>
    public static string CheckDsn(string setting, string dsn) =>
        Uri.TryCreate(dsn, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.UserInfo.Length > 0 && u.AbsolutePath.Trim('/').Length > 0 ? dsn
        : throw new InvalidDataException($"{setting}: a DSN of the form https://<key>@<host>/<project id>");

    /// <summary>The options of both apps: <paramref name="environment"/> null or empty is <see cref="DefaultEnvironment"/>. Errors only: no tracing (the rate is the SDK's default, null).
    /// No personal data, request body or breadcrumb is collected, and every event goes through <see cref="Scrub(SentryEvent)"/>.</summary>
    public static void Configure(SentryAspNetCoreOptions o, string dsn, string? environment)
    {
        o.Dsn = dsn;
        o.Environment = environment is { Length: > 0 } e ? e : DefaultEnvironment;
        o.SendDefaultPii = false;
        o.MaxRequestBodySize = RequestSize.None;
        o.CaptureFailedRequests = false;  // an outgoing call that fails is its caller's to report; the event would carry the call's address
        o.DisableSentryHttpMessageHandler = true;  // no trace headers to Steam, Discord or Cloudflare
        // breadcrumbs are log lines and addresses, which name players and their IPs: none are kept (and the logger formats nothing for them)
        o.MinimumBreadcrumbLevel = Microsoft.Extensions.Logging.LogLevel.None;
        o.SetBeforeBreadcrumb(_ => null);
        // no log entry becomes an event either: the framework's carry what they like (Blazor's failed navigation the page's whole address); the reports are the middleware's, Capture's and the apps' own
        o.MinimumEventLevel = Microsoft.Extensions.Logging.LogLevel.None;
        o.AddExceptionFilterForType<Microsoft.AspNetCore.Http.BadHttpRequestException>();  // the client's fault (a body over the limit, a malformed request), answered 4xx
        o.SetBeforeSend(Scrub);
    }

    /// <summary>The BeforeSend of both apps: the request keeps its method, its address without the query, with the matched route template as its path (<see cref="RequestPath"/>), and its headers
    /// but those of <see cref="DroppedHeaders"/>; cookies, query, body and the client's address go; the user is at most the server's numeric account id; every IP address and Steam id left in the message,
    /// the exceptions, the tags, the string extras and the headers becomes a placeholder (<see cref="ScrubText"/>).</summary>
    public static SentryEvent Scrub(SentryEvent e)
    {
        e.TransactionName = ScrubName(e.TransactionName);
        ScrubRequest(e.Request, e.TransactionName);
        e.User = Account(e.User);
        if (e.Message is { } m)
            (m.Message, m.Formatted) = (ScrubText(m.Message), ScrubText(m.Formatted));
        if (e.SentryExceptions is { } exceptions)
            foreach (var x in exceptions) x.Value = ScrubText(x.Value);
        foreach (var (key, value) in e.Tags.ToList()) e.SetTag(key, ScrubText(value));
        foreach (var (key, value) in e.Extra.ToList())
            if (value is string text) e.SetExtra(key, ScrubText(text));
        return e;
    }

    /// <summary>The text with every IP address (v4 or v6, with a zone or prefix; a port stays) as `&lt;ip&gt;` and every Steam id as `&lt;steam id&gt;`.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? ScrubText(string? text) =>
        text is null ? null
        : SteamId.Replace(Address.Replace(text, m => IPAddress.TryParse(m.Value.Split('/')[0].Split('%')[0], out _) ? "<ip>" : m.Value), "<steam id>");

    /// <summary>A failure a background task caught (and logged): reported too. Without a DSN the SDK is not started and this does nothing.</summary>
    public static void Capture(Exception e, string task) => SentrySdk.CaptureException(e, s => s.SetTag("task", task));

    /// <summary>The same for a failure whose message may hold what must not leave (an answer of another service): the caller's own text, the exception's type at most.</summary>
    public static void Capture(string message, string task) => SentrySdk.CaptureMessage(message, s => s.SetTag("task", task), SentryLevel.Error);

    /// <summary>A request's path as it may be sent: a route template's parameters by their name alone (`{code}`), and the segment of <see cref="Identifying"/> that names a person or holds a secret
    /// as `{handle}` or `{code}`.</summary>
    public static string RequestPath(string path) =>
        Identifying.Replace(Parameter.Replace(path, "{$1}"), m => m.Groups["handle"].Success ? $"/{m.Groups["handle"].Value}/{{handle}}" : $"/{m.Groups["code"].Value}/{{code}}");

    // an event's name: `GET /auth/link/{code}` when an endpoint matched, else the method and the path
    static string? ScrubName(string? name) =>
        name is not null && RequestName.Match(name) is { Success: true } m ? ScrubText($"{m.Groups[1].Value} {RequestPath(m.Groups[2].Value)}") : ScrubText(name);

    static void ScrubRequest(SentryRequest r, string? transactionName)
    {
        r.Cookies = r.QueryString = r.Fragment = null;
        r.Data = null;
        if (r.Url is { } url)
        {
            url = url.Split('?', '#')[0];
            var start = url.IndexOf("://", StringComparison.Ordinal) is >= 0 and var scheme ? url.IndexOf('/', scheme + 3) : 0;
            var (origin, path) = start < 0 ? (url, "") : (url[..start], url[start..]);
            // the matched route template stands for the path; the name of an unmatched request is its path, masked the same
            if (transactionName is not null && RequestName.Match(transactionName) is { Success: true } m && m.Groups[2].Value.Contains('{')) path = m.Groups[2].Value;
            r.Url = ScrubText(origin + RequestPath(path));
        }
        foreach (var name in r.Headers.Keys.ToList())
        {
            if (DroppedHeaders.Contains(name, StringComparer.OrdinalIgnoreCase) || DroppedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                r.Headers.Remove(name);
            else r.Headers[name] = ScrubText(r.Headers[name]);
        }
        r.Env.Remove("REMOTE_ADDR");
        foreach (var name in r.Env.Keys.ToList()) r.Env[name] = ScrubText(r.Env[name]);
    }

    /// <summary>The user an event may name: the server's numeric account id, nothing else (no name, e-mail or address, and not the SDK's id of the installation).</summary>
    static SentryUser Account(SentryUser user) =>
        user.Id is { Length: > 0 } id && id.All(char.IsAsciiDigit) ? new SentryUser { Id = id } : new SentryUser();
}
