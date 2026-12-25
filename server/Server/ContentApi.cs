// The content packages on the website's host (docs/server.md#content-packages): the signed list the operator made offline and the package files it names, served as they lie in
// `<data_dir>/content/`. The launcher on a player's PC reads them, so the reverse proxy routes /content here (docs/deploy.md). The server never signs and never reads the list:
// the launcher checks the signature and every file's SHA-256. Online only.
using System.Text.RegularExpressions;
using static Resurgence.Server.Replay;

namespace Resurgence.Server;

/// <summary>The folder of the content packages, <c>content</c> in the data folder.</summary>
public sealed record ContentFolder(string Path);

public static partial class ContentApi
{
    /// <summary>The list and its detached signature.</summary>
    public const string ListFile = "list.json", SignatureFile = "list.sig";

    /// <summary>A package file: a name the game reads (letters, digits, <c>_</c> and <c>-</c>) and the extension of an archive, its table or the archive's block list. It cannot be one of the two list files or name a path.</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\.(arc|tab|blocks)\z")]
    public static partial Regex PackageFile();

    public static void MapContent(this WebApplication app, Game game)
    {
        if (!game.State!.Online || app.Services.GetService<ContentFolder>() is not { } folder) return;
        var group = app.MapGroup("/content").RequireHost(game.Web).WithGroupName("game").WithTags("Content (web_host)");
        IResult Serve(HttpContext ctx, string name, string type)
        {
            var path = System.IO.Path.Combine(folder.Path, name);
            if (!File.Exists(path)) return TypedResults.NotFound();
            // a replaced file must show at once: the answer is revalidated against its ETag, never kept
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return TypedResults.PhysicalFile(path, type, enableRangeProcessing: true);
        }
        group.MapGet("/list", (HttpContext ctx) => Serve(ctx, ListFile, "application/json"))
            .WithName("ContentList").WithSummary("The signed list of the content packages")
            .WithDescription("The operator's `list.json` as it lies in `<data_dir>/content/`: `{packages: [{name, version, files: [{name, size, sha256}]}]}`. The launcher checks it against `/content/list.sig` and the key in its settings. 404 when none is published.")
            .Produces(200, contentType: "application/json").Produces(404);
        group.MapGet("/list.sig", (HttpContext ctx) => Serve(ctx, SignatureFile, "application/octet-stream"))
            .WithName("ContentListSignature").WithSummary("The signature of the content list")
            .WithDescription("The operator's `list.sig`: the ECDSA P-256 signature (DER) of the exact bytes of `/content/list`, made offline with SHA-256. 404 when none is published.")
            .Produces(200, contentType: "application/octet-stream").Produces(404);
        group.MapGet("/files/{name}", (HttpContext ctx, string name) => PackageFile().IsMatch(name) ? Serve(ctx, name, "application/octet-stream") : TypedResults.NotFound())
            .WithName("ContentFile").WithSummary("A content package file")
            .WithDescription("A file of `<data_dir>/content/` by its name (letters, digits, `_` and `-`, then `.arc`, `.tab` or `.blocks`), with range requests. The launcher gets the names, sizes and hashes from the list and refuses a file that does not match; a `.blocks` file (the hashes of an archive's 2,048-byte blocks) only tells it which ranges it lacks.")
            .Produces(200, contentType: "application/octet-stream").Produces(404);
    }
}
