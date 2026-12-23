using System.Web;
using System.Buffers.Text;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>The launcher's session at the community server: signed in through the player's own browser by the native-app flow (RFC 8252 loopback redirect, RFC 7636 PKCE; docs/server.md, "The loopback sign-in"):
/// the launcher listens once on 127.0.0.1, opens the server's sign-in with the SHA-256 <c>challenge</c> of a random verifier, the port and a random <c>state</c>, and the browser comes back to 127.0.0.1 with a one-time code
/// that only this launcher (it alone knows the verifier) can trade (<c>POST /auth/app/exchange</c>) for the session cookie. The cookie is kept in <paramref name="file"/>
/// protected by DPAPI for this Windows user and read again at start; <see cref="ServerCookie"/> carries it to the other <c>Server*</c> services. Who is signed in, and signing out, are <see cref="ServerSessionService"/>'s.
/// The launcher's log says when the session is loaded, saved, deleted or refused by the server, never its value.</summary>
/// <param name="http">Base address is the server, <c>UseCookies</c> off.</param>
public sealed class LauncherSessionService : ISessionService
{
    readonly ServerSessionService inner;
    readonly HttpClient http;
    readonly ServerCookie cookie;
    readonly string file;
    readonly Action<string> open;
    readonly TimeSpan wait;
    readonly ILogger log;
    readonly Func<Task<DeviceKey?>>? device;
    CancellationTokenSource? running;
    string? signInUrl;
    bool openFailed;

    public event Action? Changed;

    /// <param name="open">Opens an address in the player's browser.</param>
    /// <param name="log">The launcher's log (a <c>Resurgence.Launcher</c> category, so that it reaches launcher.log).</param>
    /// <param name="wait">How long the player has to sign in in the browser.</param>
    /// <param name="device">The device key (docs/launcher.md#device-key): the exchange binds the new session to it. Null, or no key on this PC: the session is unbound.</param>
    public LauncherSessionService(HttpClient http, ServerCookie cookie, string file, Action<string> open, ILogger log, TimeSpan? wait = null, Func<Task<DeviceKey?>>? device = null)
    {
        (this.http, this.cookie, this.file, this.open, this.log, this.wait, this.device) = (http, cookie, file, open, log, wait ?? TimeSpan.FromMinutes(5), device);
        inner = new(http, cookie, log) { KeepsLast = true };
        inner.Changed += () => Changed?.Invoke();
        cookie.Dropped += why => log.LogInformation("The session was dropped, {Why}: signed out", why);
        try
        {
            cookie.Value = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser));
            log.LogInformation("The saved session was loaded");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { log.LogInformation("No saved session: signed out"); }
        catch (Exception e) when (e is IOException or CryptographicException or UnauthorizedAccessException) // another Windows user's or damaged: signed out
        {
            log.LogWarning("The saved session could not be read ({Error}): signed out", e.GetType().Name);
        }
    }

    /// <summary>The whole address: the launcher opens it in the player's browser.</summary>
    public string? DiscordLinkUrl => http.BaseAddress is { } site ? new Uri(site, "/discord/link").AbsoluteUri : null;

    public string? BrowserSignInUrl => signInUrl;

    public bool BrowserOpenFailed => openFailed;

    public Task<Session?> CurrentAsync() => inner.CurrentAsync();

    public ServerReach Reach => inner.Reach;

    public event Action? ReachChanged { add => inner.ReachChanged += value; remove => inner.ReachChanged -= value; }

    public async Task SignOutAsync()
    {
        running?.Cancel();
        try { File.Delete(file); log.LogInformation("The saved session was deleted (sign out)"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning("The saved session could not be deleted ({Error})", e.GetType().Name); }
        await inner.SignOutAsync();
    }

    public void CancelBrowserSignIn() => running?.Cancel();

    public async Task<Result> SignInWithBrowserAsync()
    {
        running?.Cancel();
        var left = (running = new CancellationTokenSource()).Token; // the player left: no message
        const string Failed = "Signin.LinkFailed", Expired = "Signin.LinkExpired";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(left);
        timeout.CancelAfter(wait);
        var ct = timeout.Token;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        string? url = null;
        var key = device?.Invoke();  // started at the launcher's start: ready by now
        try
        {
            listener.Start();
            var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
            var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            (signInUrl, openFailed) = (url = new Uri(http.BaseAddress!, $"/auth/app/start?challenge={challenge}&port={((IPEndPoint)listener.LocalEndpoint).Port}&state={state}").AbsoluteUri, false);
            try { open(url); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException or IOException) // no browser for https, a broken association or a policy: the page offers the address to paste instead
            {
                openFailed = true;
                log.LogWarning("The browser could not be opened for the sign-in ({Error}{Code}): the page offers the address to copy", e.GetType().Name, e is System.ComponentModel.Win32Exception w ? $", Win32 error {w.NativeErrorCode}" : "");
            }

            var code = await WaitForBrowser(listener, state, ct);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);  // the browser's deadline ends here: the key and the exchange have the client's own timeout, and only the player leaving ends them
            var form = new Dictionary<string, string> { ["code"] = code, ["verifier"] = verifier };
            if (await Signed(key, "hr-exchange\n" + code, left) is var (jwk, kind, sig))  // the session is bound to the key from its start
                (form["key"], form["kind"], form["sig"]) = (jwk, kind, sig);
            using var exchange = new HttpRequestMessage(HttpMethod.Post, "/auth/app/exchange") { Content = new FormUrlEncodedContent(form) };
            exchange.Headers.Add("X-Requested-With", "launcher"); // a state-changing request must show it is not a cross-site form
            using var answer = await http.SendAsync(exchange, left);
            if (answer.StatusCode == HttpStatusCode.Forbidden && await answer.Content.ReadFromJsonAsync<Refusal>(left) is { Status: "locked" })
                return Result.Fail("Account.Locked");  // the operator locked the account since the browser confirmed (docs/server.md#account-locks)
            var prefix = ServerSessionApi.Cookie + "=";
            var set = answer.IsSuccessStatusCode && answer.Headers.TryGetValues("Set-Cookie", out var all) ? all.FirstOrDefault(c => c.StartsWith(prefix, StringComparison.Ordinal)) : null;
            if (set is null) return Result.Fail(Failed);
            var value = set.Split(';')[0][prefix.Length..];
            Save(value);
            cookie.Value = value; // only a kept session counts as signed in
            Changed?.Invoke();
            return Result.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return left.IsCancellationRequested ? new Result(false) : Result.Fail(Expired); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or SocketException or IOException or NotSupportedException or UnauthorizedAccessException or UriFormatException or JsonException) { return Result.Fail(Failed); }
        finally
        {
            listener.Stop();
            if (signInUrl == url) (signInUrl, openFailed) = (null, false); // not a newer sign-in's
        }
    }

    /// <summary>The device key's public JWK, kind and signature of <paramref name="text"/>; null without a key, when it is not ready yet (the window started it at the launcher's start), or when it does not sign within a second. The sign-in
    /// never waits for it beyond that, and it runs after the browser's deadline: the session is then unbound, and bound by the first proof. Only the player leaving the sign-in (<paramref name="left"/>) ends it.</summary>
    async Task<(string Jwk, string Kind, string Sig)?> Signed(Task<DeviceKey?>? key, string text, CancellationToken left)
    {
        try
        {
            if (key is not { IsCompletedSuccessfully: true } || key.Result is not { } k)
            {
                if (key is { IsCompleted: false }) log.LogInformation("Device key: not ready yet, the sign-in goes without it");
                return null;
            }
            return (k.Jwk, k.Kind, await Task.Run(() => k.Sign(text), left).WaitAsync(TimeSpan.FromSeconds(1), left));
        }
        catch (Exception e) when (e is not OperationCanceledException || !left.IsCancellationRequested)
        {
            log.LogWarning("Device key: the sign-in goes without it ({Error})", e.GetType().Name);
            return null;
        }
    }

    /// <summary>The status of a refused exchange (<c>banned</c>, <c>locked</c>).</summary>
    sealed record Refusal(string? Status);

    /// <summary>The browser's way back: serves 127.0.0.1 until a request carries our <paramref name="state"/> and a code (any other request, a stray one or a page that guesses the port, gets a refusal and changes nothing).</summary>
    static async Task<string> WaitForBrowser(TcpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            string? code = null;
            try
            {
                var stream = client.GetStream();
                var buf = new byte[4096];
                var n = 0;
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    limit.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        while (n < buf.Length && !Encoding.ASCII.GetString(buf, 0, n).Contains("\r\n\r\n", StringComparison.Ordinal))
                            if (await stream.ReadAsync(buf.AsMemory(n), limit.Token) is var read and > 0) n += read; else break;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { } // a silent connection (a browser's spare one)
                }
                var line = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n")[0].Split(' ');
                if (line is ["GET", var target, _] && Uri.TryCreate("http://127.0.0.1" + target, UriKind.Absolute, out var url) && url.AbsolutePath == "/")
                {
                    var q = HttpUtility.ParseQueryString(url.Query);
                    if (q["state"] is { } given && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(state))) code = q["code"];
                }
                var (status, text) = code is { Length: > 0 } ? ("200 OK", "Signed in, you can close this tab.") : ("400 Bad Request", "This is not the sign-in the app started.");
                var page = Encoding.UTF8.GetBytes($"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Hunter Resurgence</title></head><body><p>{text}</p></body></html>");
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {page.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n"), ct);
                await stream.WriteAsync(page, ct);
            }
            catch (IOException) { } // a connection that dropped before the answer (a probe, an aborted request): the wait goes on, unless the request already gave the code
            if (code is { Length: > 0 }) return code;
        }
    }

    void Save(string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
        log.LogInformation("The session was saved");
    }

    public Task<Result> SetHandleAsync(string handle) => inner.SetHandleAsync(handle);
    public Task<StartOutcome> StartAsync() => inner.StartAsync();
    public Task<bool> LicenseAcceptedAsync() => inner.LicenseAcceptedAsync();
    public Task AcceptLicenseAsync() => inner.AcceptLicenseAsync();
}
