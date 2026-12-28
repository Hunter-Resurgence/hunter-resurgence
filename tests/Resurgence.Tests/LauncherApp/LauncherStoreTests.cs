using System.Net;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;

namespace Resurgence.Tests.LauncherApp;

/// <summary>A purchase through the launcher's own service provider (its client, its cookie) against a small local server that checks a purchase as the community server does.</summary>
public sealed class LauncherStoreTests : IDisposable
{
    readonly HttpListener listener = new();
    readonly string root;
    readonly List<(string Line, string Cookie, string Form)> seen = [];
    string? storeEncoding;

    public LauncherStoreTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        root = $"http://127.0.0.1:{port}";
        listener.Prefixes.Add(root + "/");
        listener.Start();
        _ = Serve();
    }

    public void Dispose() => listener.Close();

    async Task Serve()
    {
        while (listener.IsListening)
        {
            HttpListenerContext c;
            try { c = await listener.GetContextAsync(); } catch { return; }
            var (req, res) = (c.Request, c.Response);
            var form = await new StreamReader(req.InputStream).ReadToEndAsync();
            lock (seen) seen.Add(($"{req.HttpMethod} {req.Url!.AbsolutePath}", req.Headers["Cookie"] ?? "", form));
            if (req.Url!.AbsolutePath == "/catalog/store")
            {
                // the proxy in front of the community server compresses (deploy/Caddyfile `encode zstd gzip`): this one answers gzip whatever was asked
                storeEncoding = req.Headers["Accept-Encoding"];
                using var packed = new MemoryStream();
                using (var gzip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true))
                    gzip.Write(Encoding.UTF8.GetBytes("""{"categories": [{"key": "0", "name": "Gear", "children": [{"key": "0", "name": "Hats"}]}], "items": [], "bundles": []}"""));
                (res.StatusCode, res.ContentType) = (200, "application/json");
                res.AddHeader("Content-Encoding", "gzip");
                await res.OutputStream.WriteAsync(packed.ToArray());
                res.Close();
                continue;
            }
            // the server's checks: a page of its own (the header a cross-site form cannot set), the session; item 1 is for sale, the others are not
            (int, string) reply = req.Url.AbsolutePath != "/account/buy" ? (404, "{}")
                : req.Headers["X-Requested-With"] is null ? (400, """{"status":"invalid"}""")
                : req.Headers["Cookie"] != "hr_session=secret; hr_bound=pending" ? (401, """{"status":"signed_out"}""")  // the device key's marker: this server binds nothing (404)
                : form.EndsWith("&price=10", StringComparison.Ordinal) ? (409, """{"status":"price_changed"}""")  // the price is higher than 10 now
                : form.StartsWith("id=1&", StringComparison.Ordinal) ? (200, """{"status":"bought","ems":15}""")
                : (409, """{"status":"refused"}""");
            var bytes = Encoding.UTF8.GetBytes(reply.Item2);
            (res.StatusCode, res.ContentType) = (reply.Item1, "application/json");
            await res.OutputStream.WriteAsync(bytes);
            res.Close();
        }
    }

    IStoreService SignedIn(out ServiceProvider services)
    {
        services = Resurgence.Launcher.LauncherServices.Build(null, new Uri(root));
        services.GetRequiredService<ServerCookie>().Value = "secret";
        return services.GetRequiredService<IStoreService>();
    }

    [Fact]
    public async Task BuyingSendsTheSessionAndTheHeaderOfAPageOfTheServer()
    {
        var store = SignedIn(out var services);
        using var _ = services;

        Assert.True((await store.BuyAsync(1, false, false)).Ok);

        // the launcher's services fetch /images.json in the background and the server adds that request to `seen` at any time: read a copy under the same lock
        // (before: 5 failures in 240 runs of this class, 6 at once; after: none in 240 such runs and in 30 full-suite runs, 3 at once)
        (string Line, string Cookie, string Form)[] requests;
        lock (seen) requests = [.. seen];
        var (line, cookie, form) = Assert.Single(requests, r => r.Line.EndsWith("/account/buy"));
        Assert.Equal(("POST /account/buy", "hr_session=secret; hr_bound=pending", "id=1&count=1&bundle=0&wallet=GOLD"), (line, cookie, form));
    }

    [Fact]
    public async Task ARefusedPurchaseFails()
    {
        var store = SignedIn(out var services);
        using var _ = services;

        Assert.Equal("Store.Oops", (await store.BuyAsync(2, false, false)).Error);
    }

    [Fact]
    public async Task APurchaseRefusedForAChangedPriceSaysSoAndReadsTheStoreAgain()
    {
        var store = SignedIn(out var services);
        using var _ = services;

        Assert.Equal("Store.PriceChanged", (await store.BuyAsync(2, false, false, price: 10)).Error);
        // the pictures' list and the device key's proof are fetched in the background and can arrive at any time
        lock (seen) Assert.Equal(["POST /account/buy", "GET /catalog/store"], seen.Select(s => s.Line).Where(l => l is not ("GET /images.json" or "POST /auth/device/refresh")));
    }

    // the store reply is about 775 KB: it needs the compression the launcher asks for and more than the 5 s of the other calls
    [Fact]
    public async Task TheStoreAsksForCompressionAndReadsAGzipReplyWithinThirtySeconds()
    {
        var store = SignedIn(out var services);
        using var _ = services;

        Assert.Equal(["all", "0"], (await store.CategoriesAsync()).Select(c => c.Key));
        Assert.Contains("gzip", storeEncoding);
        using var client = Resurgence.Launcher.LauncherServices.StoreClient(new Uri(root));  // the client the registration gives the store
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
    }
}
