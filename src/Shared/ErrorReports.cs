// Error tracking for the server and the website: Sentry, or a service that takes its events (GlitchTip). Off unless a DSN is set, and then the SDK is never started.
// Compiled into both apps (server/Server/Server.csproj and src/Web/Resurgence.Web.csproj link this file): what leaves either process is decided here.
// Set outside the code, a promise to players: the provider's project keeps events at most 90 days and stores no IP address, because they are told error data goes after at most three months (`Data.Keep.Text`),
// and `Data.Helpers.Text` names error-tracking providers only in general. A longer plan or another kind of provider breaks it.
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.RegularExpressions;
using Sentry;
using Sentry.AspNetCore;
using Sentry.Extensibility;
using Sentry.Protocol;

namespace Resurgence;

public static class ErrorReports
{
    public const string DefaultEnvironment = "production";

    /// <summary>The tags an event keeps (the others, the SDK's route tags and whatever an exception's data names, go): the failing task, and an alert's kind, emoji and account.</summary>
    static readonly string[] KeptTags = ["task", "alert", "alert.emoji", "account"];

    // an IPv4 address, or hex groups with two colons or more (an IPv6 candidate, perhaps ending in an IPv4 address), with an optional zone and /prefix: IPAddress.TryParse decides.
    // Not inside a longer word or number, and not the first four parts of a longer dotted version. An IPv4 address may follow a colon (`peer:203.0.113.9`), not a product's slash or a version's
    // equals sign (`Chrome/144.0.0.0`, `Version=10.0.0.0`); an IPv6 one never starts inside another's colons
    static readonly Regex Address = new(@"(?:(?<![\w.]|[A-Za-z]/|[Vv]ersion=)\d{1,3}(?:\.\d{1,3}){3}|(?<![\w.:])[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?:\d{1,3}(?:\.\d{1,3}){3})?)(?:%\w+)?(?:/\d{1,3})?(?!\w|\.\d)",
        RegexOptions.CultureInvariant);
    static readonly Regex SteamId = new(@"(?<!\d)7656(?:119|120)\d{10}(?!\d)", RegexOptions.CultureInvariant);

    // an event's name of a request: the method and the matched route template (the SDK names a request by its template, and not at all where no endpoint matched)
    static readonly Regex RequestName = new(@"^([A-Z]+) (/.*)$", RegexOptions.CultureInvariant);
    // a route template's parameter, with its constraint, default or optional mark: its name alone
    static readonly Regex Parameter = new(@"\{(\**\w*)[^}]*\}", RegexOptions.CultureInvariant);
    // the first segment of a path that no route template stands for (the game hosts' catch-all, a request no endpoint matched): kept only as a plain lowercase word (`user`, `stats`), never a handle, code or address
    static readonly Regex FirstWord = new(@"^/([a-z]{1,16})(?=/|$)(/.*)?$", RegexOptions.CultureInvariant);

    /// <summary>The DSN of the setting <paramref name="setting"/> (`sentry_dsn`, `SENTRY_DSN`): `https://&lt;key&gt;@&lt;host&gt;/&lt;project id&gt;`, https only (the reports name accounts). A DSN of another form is an
    /// <see cref="InvalidDataException"/> that names the setting and never quotes the DSN.</summary>
    public static string CheckDsn(string setting, string dsn) =>
        Uri.TryCreate(dsn, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.UserInfo.Length > 0 && u.AbsolutePath.Trim('/').Length > 0 ? dsn
        : throw new InvalidDataException($"{setting}: a DSN of the form https://<key>@<host>/<project id>");

    /// <summary>The options of both apps: <paramref name="environment"/> null or empty is <see cref="DefaultEnvironment"/>. Errors only: nothing is traced (no tracing middleware, a sampler that says no to every
    /// transaction, whatever sampling decision an incoming `sentry-trace` header carries, and no transaction is sent), and no client report or session is sent. No personal data, request body or breadcrumb is
    /// collected, and every event is rebuilt by <see cref="Scrub(SentryEvent)"/>.</summary>
    public static void Configure(SentryAspNetCoreOptions o, string dsn, string? environment)
    {
        o.Dsn = dsn;
        o.Environment = environment is { Length: > 0 } e ? e : DefaultEnvironment;
        o.SendDefaultPii = false;
        o.MaxRequestBodySize = RequestSize.None;
        o.CaptureFailedRequests = false;  // an outgoing call that fails is its caller's to report; the event would carry the call's address
        o.DisableSentryHttpMessageHandler = true;  // no trace headers to Steam, Discord or Cloudflare
        o.AutoRegisterTracing = false;  // the SDK's tracing middleware would open a transaction for a request that carries a sampled `sentry-trace`
        o.TracesSampleRate = 0;
        o.TracesSampler = _ => 0;  // the sampler trumps an incoming request's own decision
        o.SetBeforeSendTransaction(_ => null);
        o.SendClientReports = false;
        // breadcrumbs are log lines and addresses, which name players and their IPs: none are kept (and the logger formats nothing for them)
        o.MinimumBreadcrumbLevel = Microsoft.Extensions.Logging.LogLevel.None;
        o.SetBeforeBreadcrumb(_ => null);
        // no log entry becomes an event either: the framework's carry what they like (Blazor's failed navigation the page's whole address); the reports are the middleware's, Capture's and the apps' own
        o.MinimumEventLevel = Microsoft.Extensions.Logging.LogLevel.None;
        o.AddExceptionFilterForType<Microsoft.AspNetCore.Http.BadHttpRequestException>();  // the client's fault (a body over the limit, a malformed request), answered 4xx
        o.AddExceptionFilter(new GoneBrowser());
        o.SetBeforeSend(Scrub);
    }

    /// <summary>The BeforeSend of both apps: the event that is sent is built new from an allowlist, so what the SDK or the scope added (contexts such as the visitor's culture, the trace and its
    /// sampling context, headers, modules, extras, breadcrumbs, an exception's message and data) never leaves. It keeps the level, the logger, the release and environment, the message (every IP address and
    /// Steam id in it a placeholder, <see cref="ScrubText"/>), the tags of <see cref="KeptTags"/>, the user at most as the server's numeric account id, and for each exception its type, module, stack
    /// and, of its mechanism, the kind alone; no text of an exception. Only a failure (an event with an exception) keeps request details: the method and the address without its query, with the matched
    /// route template as its path (<see cref="RequestPath"/>), and its name. An alert or a task's message carries no request, whatever request it was raised in.</summary>
    public static SentryEvent Scrub(SentryEvent e)
    {
        var failures = e.SentryExceptions?.ToList() ?? [];
        var clean = new SentryEvent
        {
            Level = e.Level,
            Logger = e.Logger,
            Release = e.Release,
            Environment = e.Environment,
            Fingerprint = [.. e.Fingerprint.Select(f => ScrubText(f))],
            User = Account(e.User),
            Message = e.Message is { } m ? new SentryMessage { Message = ScrubText(m.Message), Formatted = ScrubText(m.Formatted) } : null,
            SentryExceptions = failures.Count > 0 ? failures.Select(Failure).ToList() : null,
        };
        clean.Sdk.Name = e.Sdk.Name;
        clean.Sdk.Version = e.Sdk.Version;
        foreach (var tag in KeptTags)
            if (e.Tags.TryGetValue(tag, out var value)) clean.SetTag(tag, ScrubText(value));
        if (failures.Count > 0)
        {
            clean.TransactionName = ScrubName(e.TransactionName);
            clean.Request = Request(e.Request, clean.TransactionName);
        }
        return clean;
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

    /// <summary>A route template as it may be sent: its parameters by their name alone (`{code}`).</summary>
    public static string RequestPath(string template) => Parameter.Replace(template, "{$1}");

    // an event's name: `GET /auth/link/{code}`; none where no endpoint matched
    static string? ScrubName(string? name) =>
        name is not null && RequestName.Match(name) is { Success: true } m ? ScrubText($"{m.Groups[1].Value} {RequestPath(m.Groups[2].Value)}") : null;

    // the request of a failure: the method, and the address with the template of the matched endpoint as its path; where none matched (or the template is a catch-all) the path's first word only
    static SentryRequest Request(SentryRequest r, string? transactionName)
    {
        var clean = new SentryRequest { Method = r.Method };
        if (r.Url is { } url)
        {
            url = url.Split('?', '#')[0];
            var start = url.IndexOf("://", StringComparison.Ordinal) is >= 0 and var scheme ? url.IndexOf('/', scheme + 3) : 0;
            var (origin, path) = start < 0 ? (url, "") : (url[..start], url[start..]);
            path = transactionName is not null && RequestName.Match(transactionName).Groups[2] is { Success: true } template && !template.Value.Contains("{*") ? template.Value : Unmatched(path);
            clean.Url = ScrubText(origin + path);
        }
        return clean;
    }

    static string Unmatched(string path) =>
        path.Length <= 1 ? path : FirstWord.Match(path) is { Success: true } m ? $"/{m.Groups[1].Value}" + (m.Groups[2].Length > 0 ? "/{path}" : "") : "/{path}";

    // an exception as it may be sent: its type, its module and its stack, and of the mechanism the kind and the place in a chain of inner exceptions; never its message, its data or its help link
    static SentryException Failure(SentryException x) => new()
    {
        Type = x.Type,
        Module = x.Module,
        ThreadId = x.ThreadId,
        Stacktrace = x.Stacktrace,
        Mechanism = x.Mechanism is { } m
            ? new Mechanism { Type = m.Type, Handled = m.Handled, Source = m.Source, ExceptionId = m.ExceptionId, ParentId = m.ParentId, IsExceptionGroup = m.IsExceptionGroup, Synthetic = m.Synthetic }
            : null,
    };

    /// <summary>The user an event may name: the server's numeric account id, nothing else (no name, e-mail or address, and not the SDK's id of the installation).</summary>
    static SentryUser Account(SentryUser user) =>
        user.Id is { Length: > 0 } id && id.All(char.IsAsciiDigit) ? new SentryUser { Id = id } : new SentryUser();

    /// <summary>What Blazor itself throws once the browser of a website circuit is gone (docs/website.md#error-tracking): no fault of the site.
    /// The SDK asks this of each exception inside an AggregateException too, and drops the whole only when it says yes to all of them.
    /// A circuit upload's <see cref="TimeoutException"/> is not one: it also comes when the website stops reading while the browser is there, so it is reported.</summary>
    sealed class GoneBrowser : IExceptionFilter
    {
        public bool Filter(Exception e) => e switch
        {
            // a script call after the circuit's end. Only Blazor's JS runtime throws it; its upload stream releases its script reference without awaiting it
            Microsoft.JSInterop.JSDisconnectedException => true,
            // an async call from the page's script that ended after its circuit: RemoteJSRuntime.EndInvokeDotNet answers a client it no longer has, with no null check
            NullReferenceException => new StackTrace(e).GetFrames().Select(f => f.GetMethod())
                    .FirstOrDefault(m => m?.DeclaringType?.FullName != "Microsoft.AspNetCore.SignalR.ClientProxyExtensions")  // the send itself, when not inlined
                is { Name: "EndInvokeDotNet", DeclaringType.FullName: "Microsoft.AspNetCore.Components.Server.Circuits.RemoteJSRuntime" },
            _ => false,
        };
    }
}
