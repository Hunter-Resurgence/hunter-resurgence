using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The gallery zip through the launcher's own service provider (its clients) against a small local server that takes 6 s over it: longer than the 5 s of the other calls.
/// A real zip can take 20 s and more; the zip's limit is <see cref="ServerProfileService.ZipTimeout"/>.</summary>
public sealed class LauncherGalleryZipTests : IDisposable
{
    readonly HttpListener listener = new();
    readonly string root;

    public LauncherGalleryZipTests()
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
            _ = Answer(c);  // the two slow requests are under way at once
        }
    }

    static async Task Answer(HttpListenerContext c)
    {
        var slow = c.Request.Url!.AbsolutePath is "/account/gallery/zip" or "/account/gallery/delete";
        if (slow) await Task.Delay(TimeSpan.FromSeconds(6));
        c.Response.StatusCode = slow ? 200 : 404;  // 404: this server binds no device key and has no pictures
        try
        {
            if (slow) await c.Response.OutputStream.WriteAsync(new byte[] { 1, 2, 3 });
            c.Response.Close();
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException) { }  // the caller gave up
    }

    [Fact]
    public async Task TheLauncherWaitsForASlowGalleryZipAndStillGivesUpOnOtherCallsAfterFiveSeconds()
    {
        using var services = Resurgence.Launcher.LauncherServices.Build(null, new Uri(root));
        services.GetRequiredService<ServerCookie>().Value = "secret";
        var profile = services.GetRequiredService<IProfileService>();

        var zip = profile.GalleryZipAsync("Fox");
        var other = profile.DeleteGalleryImageAsync(1);

        Assert.False((await other).Ok);
        using var file = (await zip).Value!;
        var taken = new MemoryStream();
        await file.CopyToAsync(taken, TestContext.Current.CancellationToken);
        Assert.Equal([1, 2, 3], taken.ToArray());
        // 6 s would pass with any limit above it: a real zip can take 20 s and more to start
        using var client = Resurgence.Launcher.LauncherServices.GalleryClient(new Uri(root));
        Assert.True(client.Timeout > TimeSpan.FromSeconds(30));
    }
}
