// The content packages on the website's host (docs/server.md#content-packages): the signed list the operator made offline and the package files it names, served as they lie in
// `<data_dir>/content/`. The launcher on a player's PC reads them, so the reverse proxy routes /content here (docs/deploy.md). The server never signs or checks the list (at a harvest of an event species it only records its hash,
// package names and versions, ClientSpecies.cs): the launcher checks the signature and every file's SHA-256. With `content_sign_in` only a signed-in player gets them. Every read is counted (ContentCounts.cs). Online only.
// The list is signed offline and the server has no key, on purpose: a stolen server cannot make a launcher accept a file. Never move the key or the signing onto the server.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Resurgence.Server.Replay;

namespace Resurgence.Server;

/// <summary>The folder of the content packages, <c>content</c> in the data folder.</summary>
public sealed record ContentFolder(string Path);

public static partial class ContentApi
{
    /// <summary>The list and its detached signature.</summary>
    public const string ListFile = "list.json", SignatureFile = "list.sig";

    /// <summary>A package file: a name the game reads (letters, digits, <c>_</c> and <c>-</c>) and the extension of an archive, its table or its block list. It cannot be one of the two list files or name a path.</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\.(arc|tab|blocks)\z")]
    public static partial Regex PackageFile();

    /// <summary>Is `content_sign_in` on (read at each request).</summary>
    // Operator: switch `content_sign_in` on only when nearly all players have a launcher that sends the session with the content requests: older released launchers send none and get no content.
    public static bool SignInRequired(Game game) => (bool?)game.Cfg["content_sign_in"] == true;

    /// <summary>Is the request for one of the three routes while the setting is on: the session guard also covers these routes then.</summary>
    public static bool SessionGuarded(Game game, HttpRequest r) => SignInRequired(game) && string.Equals(r.Host.Host, game.Web, StringComparison.OrdinalIgnoreCase)
        && (r.Path.StartsWithSegments("/content/list") || r.Path.StartsWithSegments("/content/list.sig") || r.Path.StartsWithSegments("/content/files"));

    public static void MapContent(this WebApplication app, Game game)
    {
        if (!game.State!.Online || app.Services.GetService<ContentFolder>() is not { } folder) return;
        var state = game.State;
        var counts = app.Services.GetRequiredService<ContentCounts>();
        counts.WriteWhileRunning(app.Lifetime, app.Services.GetRequiredService<Loops>());
        var group = app.MapGroup("/content").RequireHost(game.Web).WithGroupName("game").WithTags("Content (web_host)");

        // name null: not the name of a package file; counted null: nothing to count (the signature goes with every read of the list)
        IResult Serve(HttpContext ctx, string? name, string type, ContentCounts.Read? counted)
        {
            var cookie = SignIn.CookieOf(ctx.Request.Headers.Cookie.ToString(), SignIn.SessionCookie);
            var banned = false;
            var signedIn = cookie is not null && state.Store.FindWebSession(cookie, out banned) is not null;
            var required = SignInRequired(game);
            // `private, no-store` on every answer: else a shared cache (the CDN) would keep an answer meant for a signed-in player and hand it to everyone
            if (required) ctx.Response.Headers.CacheControl = "private, no-store";
            var path = name is null ? null : System.IO.Path.Combine(folder.Path, name);
            var exists = path is not null && File.Exists(path);
            // a download in many ranges counts once: only a request from the file's first byte
            if (counted is { } read && exists && (ctx.Request.GetTypedHeaders().Range is not { } range || range.Ranges.First().From == 0))
                counts.Add(read, signedIn ? ContentCounts.Session.SignedIn : cookie is null ? ContentCounts.Session.None : ContentCounts.Session.Stale);
            if (required && !signedIn)  // an account on hold is signed in like every other: nothing here looks at holds
                return TypedResults.Json(new JsonObject { ["error"] = banned ? "banned" : "signed_out" }, statusCode: banned ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized);
            if (!exists) return TypedResults.NotFound();
            // a replaced file must show at once: the answer is revalidated against its Last-Modified, never kept
            if (!required) ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return TypedResults.PhysicalFile(path!, type, enableRangeProcessing: true);
        }

        const string SignInNote = " With `content_sign_in` of settings.json only for a signed-in player (the `hr_session` cookie): 401 `signed_out` without a valid session, 403 `banned` for a banned account, and every answer `Cache-Control: private, no-store`.";
        group.MapGet("/list", (HttpContext ctx) => Serve(ctx, ListFile, "application/json", ContentCounts.Read.List))
            .WithName("ContentList").WithSummary("The signed list of the content packages")
            .WithDescription("The operator's `list.json` as it lies in `<data_dir>/content/`: `{packages: [{name, version, files: [{name, size, sha256}]}]}`. The launcher checks it against `/content/list.sig` and the key in its settings. 404 when none is published." + SignInNote)
            .Produces(200, contentType: "application/json").Produces(401).Produces(403).Produces(404);
        group.MapGet("/list.sig", (HttpContext ctx) => Serve(ctx, SignatureFile, "application/octet-stream", null))
            .WithName("ContentListSignature").WithSummary("The signature of the content list")
            .WithDescription("The operator's `list.sig`: the ECDSA P-256 signature (DER) of the exact bytes of `/content/list`, made offline with SHA-256. 404 when none is published." + SignInNote)
            .Produces(200, contentType: "application/octet-stream").Produces(401).Produces(403).Produces(404);
        group.MapGet("/files/{name}", (HttpContext ctx, string name) => Serve(ctx, PackageFile().IsMatch(name) ? name : null, "application/octet-stream", ContentCounts.Read.File))
            .WithName("ContentFile").WithSummary("A content package file")
            .WithDescription("A file of `<data_dir>/content/` by its name (letters, digits, `_` and `-`, then `.arc`, `.tab` or `.blocks`, the operator's block list of an archive), with range requests. The launcher gets the names, sizes and hashes from the list and refuses a file that does not match." + SignInNote)
            .Produces(200, contentType: "application/octet-stream").Produces(401).Produces(403).Produces(404);
    }
}
