using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Resurgence.Tests.ServicesTests;

/// <summary>A request a test server or a fake handler saw: <c>Cookie</c> is null without one, <c>Marked</c> says the header of a page of the server (<c>X-Requested-With</c>) was sent.</summary>
public sealed record Seen(HttpMethod Method, string PathAndQuery, string? Cookie, bool Marked, string Body)
{
    public string Path => PathAndQuery.Split('?')[0];
}

/// <summary>Answers each request of a service in memory: <paramref name="answer"/> gets what was sent and says the status and JSON body.</summary>
public sealed class Canned(Func<Seen, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
{
    public List<Seen> Requests { get; } = [];

    public Canned(HttpStatusCode status, string body) : this(_ => (status, body)) { }

    public HttpClient Client() => new(this) { BaseAddress = new Uri("http://server.test:8080") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var seen = new Seen(request.Method, request.RequestUri!.PathAndQuery, request.Headers.TryGetValues("Cookie", out var c) ? c.Single() : null,
            request.Headers.Contains("X-Requested-With"), request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
        Requests.Add(seen);
        var (status, body) = answer(seen);
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}

/// <summary>A server nobody answers for: every request fails as a network that is down does.</summary>
public sealed class Down : HttpMessageHandler
{
    public HttpClient Client() => new(this) { BaseAddress = new Uri("http://server.test:8080") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("no route");
}

/// <summary>Two real HTTP servers: <see cref="Root"/> (127.0.0.1) answers every request with a redirect to another host name (localhost), which answers 200. Both keep the <c>Cookie</c> they got.</summary>
public sealed class Redirecting : IDisposable
{
    readonly HttpListener from, to;

    public List<string?> Asked { get; } = [];
    public List<string?> Elsewhere { get; } = [];
    public Uri Root { get; }

    public Redirecting()
    {
        (to, var there) = Listen("localhost");
        (from, Root) = Listen("127.0.0.1");
        _ = Serve(to, Elsewhere, r => r.StatusCode = 200);
        _ = Serve(from, Asked, r => { r.StatusCode = 302; r.RedirectLocation = new Uri(there, "/elsewhere").AbsoluteUri; });
    }

    static (HttpListener, Uri) Listen(string host)
    {
        // a port probed and freed first can be taken by a parallel test's server before this one binds it: try another
        for (var attempt = 0; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var root = $"http://{host}:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            probe.Stop();
            var listener = new HttpListener();
            listener.Prefixes.Add(root);
            try { listener.Start(); return (listener, new(root)); }
            catch (HttpListenerException) when (attempt < 5) { }
        }
    }

    static async Task Serve(HttpListener listener, List<string?> cookies, Action<HttpListenerResponse> answer)
    {
        while (listener.IsListening)
        {
            HttpListenerContext c;
            try { c = await listener.GetContextAsync(); } catch { return; }
            lock (cookies) cookies.Add(c.Request.Headers["Cookie"]);
            answer(c.Response);
            c.Response.Close();
        }
    }

    public void Dispose()
    {
        from.Close();
        to.Close();
    }
}

/// <summary>A real HTTP server on 127.0.0.1 and a free port: <paramref name="answer"/> says the status and JSON body of each request, which is kept in <see cref="Requests"/>.</summary>
public sealed class Loopback : IDisposable
{
    readonly HttpListener listener = new();
    readonly Func<Seen, (int Status, string Body)> answer;

    public List<Seen> Requests { get; } = [];
    public Uri Root { get; }

    public Loopback(Func<Seen, (int Status, string Body)> answer)
    {
        this.answer = answer;
        // a port probed and freed first can be taken by a parallel test's server before this one binds it: try another
        for (var attempt = 0; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            listener.Prefixes.Clear();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { listener.Start(); Root = new($"http://127.0.0.1:{port}"); break; }
            catch (HttpListenerException) when (attempt < 5) { }
        }
        _ = Serve();
    }

    public HttpClient Client() => new() { BaseAddress = Root };

    async Task Serve()
    {
        while (listener.IsListening)
        {
            HttpListenerContext c;
            try { c = await listener.GetContextAsync(); } catch { return; }
            var (req, res) = (c.Request, c.Response);
            var body = await new StreamReader(req.InputStream, Encoding.UTF8).ReadToEndAsync();
            var seen = new Seen(new HttpMethod(req.HttpMethod), req.Url!.PathAndQuery, req.Headers["Cookie"], req.Headers["X-Requested-With"] is not null, body);
            lock (Requests) Requests.Add(seen);
            var (status, text) = answer(seen);
            (res.StatusCode, res.ContentType) = (status, "application/json");
            await res.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text));
            res.Close();
        }
    }

    public void Dispose() => listener.Close();
}
