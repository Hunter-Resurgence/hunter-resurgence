using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The launcher's device key and its proof (#1761, docs/launcher.md#device-key), with a software key of the tests' own name (never the player's key) and a small fake server.</summary>
public sealed class DeviceKeyTests
{
    static bool Verifies(string jwk, string text, string sig)
    {
        var k = JsonNode.Parse(jwk)!;
        using var ec = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = Base64Url.DecodeFromChars((string)k["x"]!), Y = Base64Url.DecodeFromChars((string)k["y"]!) } });
        return ec.VerifyData(Encoding.UTF8.GetBytes(text), Base64Url.DecodeFromChars(sig), HashAlgorithmName.SHA256);
    }

    [Fact]
    public void ASoftwareKeyIsMadeOnceKeptAndSignsWhatItsPublicKeyVerifies()
    {
        var name = "HunterResurgence.Tests." + Guid.NewGuid().ToString("N");
        var made = DeviceKey.Open(NullLogger.Instance, name, [CngProvider.MicrosoftSoftwareKeyStorageProvider]);
        try
        {
            Assert.NotNull(made);
            Assert.Equal("soft", made.Kind);
            Assert.Equal(["crv", "kty", "x", "y"], JsonNode.Parse(made.Jwk)!.AsObject().Select(p => p.Key));
            Assert.True(Verifies(made.Jwk, "hr-device\nnonce", made.Sign("hr-device\nnonce")));
            Assert.False(Verifies(made.Jwk, "hr-device\nother", made.Sign("hr-device\nnonce")));
            using var again = DeviceKey.Open(NullLogger.Instance, name, [CngProvider.MicrosoftSoftwareKeyStorageProvider]);
            Assert.Equal(made.Jwk, again!.Jwk);  // the next start opens the same key
            Assert.Throws<CryptographicException>(() => CngKey.Open(name, CngProvider.MicrosoftSoftwareKeyStorageProvider).Export(CngKeyBlobFormat.EccPrivateBlob));  // it never leaves the PC
        }
        finally
        {
            made?.Delete();
            made?.Dispose();
        }
    }

    /// <summary>The server's device routes as the launcher sees them; every other request is recorded with its cookie.</summary>
    sealed class Server(DeviceKey key) : HttpMessageHandler
    {
        public readonly List<string> Seen = [];
        public bool Bound, Refuse, Off, Down;
        int proofs;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var cookie = string.Join("; ", request.Headers.TryGetValues("Cookie", out var c) ? c : []);
            lock (Seen) Seen.Add($"{path} {cookie}");
            if (!path.StartsWith("/auth/device/", StringComparison.Ordinal)) return Json(200, "{}");
            if (Down) throw new HttpRequestException("no network");
            if (Off) return Json(404, """{"status":"off"}""");
            Assert.Equal(("launcher", "HunterResurgence-Launcher/9.9.9"), (request.Headers.GetValues("X-Requested-With").Single(), request.Headers.UserAgent.ToString()));  // rule D holds the session to the launcher's User-Agent
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            if (form["sig"] is not { } sig) return Json(200, """{"nonce":"n1"}""");
            Assert.True(Verifies(form["key"]!, "hr-device\n" + form["nonce"], sig));
            Assert.Equal((key.Jwk, "soft"), (form["key"], form["kind"]));
            if (path == "/auth/device/refresh" && !Bound) return Json(409, """{"status":"bind"}""");
            if (Refuse) return Json(409, """{"status":"refused"}""");
            Bound = true;
            return Json(200, $$"""{"status":"ok","bound":"proof{{++proofs}}","expires":900}""");
        }

        static HttpResponseMessage Json(int status, string body) => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    sealed class Fixture : IDisposable
    {
        public readonly DeviceKey? Key;
        public readonly Server Server;
        public long Ticks = 1000;
        readonly HttpClient http;

        public Fixture(bool withKey = true)
        {
            Key = withKey ? new DeviceKey(CngKey.Create(CngAlgorithm.ECDsaP256), "soft") : null;  // an ephemeral key: nothing kept
            Server = new Server(Key ?? new DeviceKey(CngKey.Create(CngAlgorithm.ECDsaP256), "soft"));
            var proof = new DeviceProof(() => Task.FromResult(Key), NullLogger.Instance, () => Ticks);
            http = new HttpClient(new DeviceProofHandler(proof) { InnerHandler = Server }) { BaseAddress = new Uri("http://server.test") };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("HunterResurgence-Launcher/9.9.9");
        }

        public async Task<string> Get(string path = "/auth/me", string session = "s1")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (session != "") request.Headers.Add("Cookie", $"{ServerSessionApi.Cookie}={session}");
            (await http.SendAsync(request, TestContext.Current.CancellationToken)).Dispose();
            lock (Server.Seen) return Server.Seen[^1];
        }

        public string[] Device() { lock (Server.Seen) return [.. Server.Seen.Where(s => s.StartsWith("/auth/device/", StringComparison.Ordinal)).Select(s => s.Split(' ')[0])]; }

        public void Dispose() { http.Dispose(); Key?.Dispose(); }
    }

    [Fact]
    public async Task AnUnboundSessionIsBoundBeforeItsFirstRequestAndEveryRequestCarriesTheProof()
    {
        using var f = new Fixture();
        Assert.Equal("/auth/me hr_session=s1; hr_bound=proof1", await f.Get());
        Assert.Equal(["/auth/device/refresh", "/auth/device/refresh", "/auth/device/bind"], f.Device());  // a nonce, refused for an unbound session, the same signed nonce to bind
        Assert.Equal("/account/inventory hr_session=s1; hr_bound=proof1", await f.Get("/account/inventory"));
        Assert.Equal(3, f.Device().Length);  // the proof is good for 10 minutes: no new one
        Assert.Equal("/hunters ", await f.Get("/hunters", ""));  // without the session cookie: nothing added, nothing asked
        Assert.Equal(3, f.Device().Length);
    }

    [Fact]
    public async Task AfterTenMinutesOrASleepTheProofIsFetchedAgainBeforeTheRequest()
    {
        using var f = new Fixture();
        f.Server.Bound = true;  // bound at the sign-in's exchange
        await f.Get();
        Assert.Equal(["/auth/device/refresh", "/auth/device/refresh"], f.Device());
        f.Ticks += (long)TimeSpan.FromMinutes(10).TotalMilliseconds - 1;
        Assert.EndsWith("hr_bound=proof1", await f.Get());
        f.Ticks += 1 + (long)TimeSpan.FromHours(8).TotalMilliseconds;  // the PC slept for the night: the tick count went on
        Assert.Equal("/auth/me hr_session=s1; hr_bound=proof2", await f.Get());
        Assert.Equal(4, f.Device().Length);
        Assert.EndsWith("hr_bound=proof3", await f.Get(session: "s2"));  // a new sign-in: its own proof
    }

    [Fact]
    public async Task ARefusedKeyBindingOffAndNoKeyLeaveTheRequestsWithoutAProofAndAskNoMoreForTenMinutes()
    {
        using var refused = new Fixture();
        refused.Server.Refuse = true;
        Assert.Equal("/auth/me hr_session=s1", await refused.Get());
        Assert.Equal("/auth/me hr_session=s1", await refused.Get());
        Assert.Equal(3, refused.Device().Length);  // no loop

        using var off = new Fixture();
        off.Server.Off = true;
        Assert.Equal("/auth/me hr_session=s1", await off.Get());
        Assert.Equal("/auth/me hr_session=s1", await off.Get());
        Assert.Single(off.Device());

        using var none = new Fixture(withKey: false);  // Wine, or a PC whose stores keep no key
        Assert.Equal("/auth/me hr_session=s1", await none.Get());
        Assert.Equal("/auth/me hr_session=s1", await none.Get());
        Assert.Single(none.Device());
    }

    [Fact]
    public async Task ANetworkFailureOfTheProofFailsTheRequestInsteadOfSendingItWithoutAndTheNextOneTriesAgain()
    {
        using var f = new Fixture();
        f.Server.Bound = true;
        await f.Get();
        f.Ticks += (long)TimeSpan.FromMinutes(11).TotalMilliseconds;  // after a wake, the network not back yet
        f.Server.Down = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => f.Get("/account/inventory"));
        Assert.DoesNotContain(f.Server.Seen, s => s.StartsWith("/account/inventory", StringComparison.Ordinal));  // never sent without its proof
        f.Server.Down = false;
        Assert.Equal("/account/inventory hr_session=s1; hr_bound=proof2", await f.Get("/account/inventory"));
    }
}
