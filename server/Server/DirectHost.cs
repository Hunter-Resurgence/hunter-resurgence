// The game's web host under the project's own public name, `game_direct_host` (docs/server.md#the-game-without-the-player-kit): the launcher points the game there, so a player's PC
// needs no hosts block, certificate or forwarder. Such a request is routed as a `game_web_host` request (that name stays the key of the routes and the mirror),
// and its reply names the direct host instead: the mirror's pages and scripts, the data files and the server's own URLs hold the canonical name, rewritten here, in one place, on the way out.
// What it reaches, on purpose: the routes of `game_web_host`, its sign-in routes (/auth/*, the token refresh and the start page's launch among them) included, and nothing else; the admin API and the routes bound to
// `web_host` (/account, /hunters, /catalog, /news, /content) are not answered there. A route added with RequireHost(game.Web, game.GameWeb) opens it on the direct host.
// The crash reporter's library loads after the game's start, so the launcher's host patch does not move its requests: they need the launcher's own redirect.
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace Resurgence.Server;

public sealed class DirectHost
{
    /// <summary>The request's <see cref="HttpContext.Items"/> key: set to this server's DirectHost when the request named the direct host.</summary>
    public const string Key = "direct_host";
    /// <summary>What a plain `http` link to the canonical host becomes: the game's pages are served on HTTPS under the direct name.</summary>
    const string PlainHttp = "https";
    static readonly string[] TextTypes = ["/json", "+json", "/javascript", "/x-javascript", "/ecmascript", "/xml", "+xml", "/x-www-form-urlencoded"];
    /// <summary>The `X-Robots-Tag` of every reply to the direct host: no search engine indexes it (the game ignores the header).
    /// Accepted: the 500 reply of an unhandled error carries none; an error page is not indexed anyway.</summary>
    public const string NoIndex = "noindex, nofollow";
    static readonly byte[] Robots = "User-agent: *\nDisallow: /\n"u8.ToArray();

    // The original website's pages and files the mirror of `game_web_host` holds (docs/server.md#the-game-without-the-player-kit): the front page and its entry pages, its script,
    // style, manifest and browser config in the versioned app folder (`*` stands for the version; the game page's client.js, libs.js, client.css, libs.css and locale scripts
    // beside them are not listed), and the site icons. The game loads none of them, but the in-game page links to `/store` (item tiles, locked avatars, the no-tents text, the
    // trial text; the mirror has no store page: a 404) and to `/` (the header logo: the old front page): on the direct host those clicks now lead to the project's site.
    // Prefix: the path starts with it, else the whole path. A path missing here is served as before: when unsure, leave it out (a game path redirected would break a feature
    // for every player).
    static readonly (string Path, bool Prefix)[] SitePaths =
    [
        ("/", false), ("/index.html", false), ("/login", false), ("/store", false), ("/store/", false), ("/stats", false), ("/stats/", true),
        ("/static/app/*/web.js", false), ("/static/app/*/web.css", false), ("/static/app/*/manifest.webmanifest", false), ("/static/app/*/browserconfig.xml", false),
        ("/favicon.ico", false), ("/apple-touch-icon", true), ("/static/icon-", true), ("/static/favicon.", true),
    ];
    static readonly Regex AppFolder = new(@"\A/static/app/[^/]+/", RegexOptions.ECMAScript);

    readonly Regex canonical;

    /// <summary>The direct host's name, lower case.</summary>
    public string Name { get; }

    // Only the full name of `game_web_host` is replaced, never its bare parent domain: the in-game page's script tests the page's own address for that domain, and the locale texts name it.
    public DirectHost(string canonicalHost, string name)
    {
        Name = name;
        var c = Whole(canonicalHost);
        // `http` before `://`, `:\/\/` (JSON) or `%3A%2F%2F` (URL-encoded) and the host; and the host's name wherever it is (after `https://`, `//`, or bare), except the launch URL's:
        // its host stays `game_web_host` (the game only looks in it for its word and never connects to it)
        canonical = new($@"(?<scheme>http)(?=(?::|%3A)(?:\\?/|%2F){{2}}{c})|(?<!{Regex.Escape(ProtocolLiterals.LaunchScheme)}:(?:\\?/){{2}}){c}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>The start's log line of the settings: the direct host in force and whether `GET /stats/game` announces it; null without `game_direct_host`.</summary>
    public static string? StartLine(System.Text.Json.Nodes.JsonObject cfg) =>
        (string?)cfg["game_direct_host"] is not { } name ? null
        : $"direct host: {name}, answered as {cfg["game_web_host"]}; game_direct {((bool?)cfg["game_direct"] == true ? "on: GET /stats/game announces it" : "off: not announced")}";

    /// <summary>A pattern of the host name as a whole name, never part of a longer one: not after a letter, digit, hyphen or dot (but after `%2F`, a URL-encoded `/`), and not before a letter,
    /// digit or hyphen, or a dot and another label (a dot that ends a sentence, a `:port`, `/`, a quote or the end are fine). Shared by the rewrite and <see cref="CheckHosts"/>.</summary>
    public static string Whole(string host) => $@"(?:(?<=%2F)|(?<![a-z0-9.-])){Regex.Escape(host)}(?![a-z0-9-]|\.[a-z0-9-])";

    string Named(Match m) => m.Groups["scheme"].Success ? PlainHttp : Name;

    /// <summary>The direct host's own reply, before routing: `/robots.txt`, which disallows everything, and a website path's redirect to the same path and query on
    /// `https://<paramref name="site"/>` (`web_host`); null for any other path, answered as `game_web_host`.</summary>
    public static Reply? Answer(PathString path, QueryString query, string site)
    {
        if (path.Value == "/robots.txt")
            return new(200, [("Content-Type", "text/plain; charset=utf-8")], Robots, "direct");
        var key = AppFolder.Replace(path.Value ?? "", "/static/app/*/");
        return SitePaths.Any(s => s.Prefix ? key.StartsWith(s.Path, StringComparison.Ordinal) : key == s.Path)
            ? new(302, [("Location", $"https://{site}{path.ToUriComponent()}{query.ToUriComponent()}")], [], "direct") : null;
    }

    /// <summary>The `Cache-Control` directive that keeps Cloudflare from changing an HTML reply: it injects its bot-detection script (`/cdn-cgi/challenge-platform/...`, which the game's browser then loads and posts to on every page) into HTML
    /// replies unless they carry it ([Cloudflare's JavaScript Detections](https://developers.cloudflare.com/cloudflare-challenges/challenge-types/javascript-detections/): "If your origin sends a `no-transform` header"). The reply to the direct host gets it on every HTML reply (#1132).
    /// It also stops Cloudflare's other changes of that reply, compression included: the direct host's HTML goes out uncompressed. Caching is the same (Cloudflare keeps no HTML without a cache rule).</summary>
    public const string NoTransform = "no-transform";

    /// <summary>The reply with the canonical host's name replaced by the direct one in every header value and, for a text body, in the body, and `no-transform` added to the `Cache-Control` of an HTML reply (<see cref="NoTransform"/>). A binary body is never touched.</summary>
    public Reply Rewrite(Reply reply)
    {
        var headers = reply.Headers.ConvertAll(h => (h.Name, canonical.Replace(h.Value, Named)));
        if (ContentType(headers) is { } type && type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
            AddNoTransform(headers);
        var text = reply.Body.Length > 0 && IsText(ContentType(reply.Headers), reply.Body) ? Encoding.Latin1.GetString(reply.Body) : null;  // Latin1 keeps every other byte as it was
        var named = text is null ? null : canonical.Replace(text, Named);
        return reply with { Headers = headers, Body = ReferenceEquals(named, text) ? reply.Body : Encoding.Latin1.GetBytes(named!) };
    }

    /// <summary>`no-transform` appended to the reply's first `Cache-Control` (its other directives stay as they are), or a `Cache-Control: no-transform` when it has none; nothing when a `Cache-Control` already has it.</summary>
    static void AddNoTransform(List<(string Name, string Value)> headers)
    {
        var cache = headers.FindIndex(h => h.Name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase));
        if (cache < 0)
            headers.Add(("Cache-Control", NoTransform));
        else if (!headers.Any(h => h.Name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase)
                                   && h.Value.Split(',').Any(d => d.Trim().Equals(NoTransform, StringComparison.OrdinalIgnoreCase))))
            headers[cache] = ("Cache-Control", headers[cache].Value.Trim() is { Length: > 0 } value ? $"{value}, {NoTransform}" : NoTransform);
    }

    public static string? ContentType(List<(string Name, string Value)> headers) =>
        headers.FirstOrDefault(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>Text by the Content-Type (HTML, CSS, plain text, JavaScript, JSON, XML, a form, a web manifest); without one, a body with no NUL byte that is valid UTF-8.</summary>
    public static bool IsText(string? type, byte[] body) =>
        type is null ? !body.AsSpan().Contains((byte)0) && Utf8.IsValid(body)
            : type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || TextTypes.Any(t => type.Contains(t, StringComparison.OrdinalIgnoreCase));
}
