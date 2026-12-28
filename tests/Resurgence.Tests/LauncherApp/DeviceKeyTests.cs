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

    [Fact]
    public void AKeptKeyThatDoesNotOpenIsMadeAgainAtItsThirdRunInARowAndOnlyAKeyGoneErrorCountsAsALostKey()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hr-device-misses-{Guid.NewGuid():N}.txt");
        try
        {
            Assert.False(DeviceKey.Missed(path, opened: false));
            Assert.False(DeviceKey.Missed(path, opened: true));  // it opened at the next start (a busy TPM): the count starts again
            Assert.False(DeviceKey.Missed(path, opened: false));
            Assert.False(DeviceKey.Missed(path, opened: false));
            Assert.True(DeviceKey.Missed(path, opened: false));  // a cleared TPM: three starts in a row
            Assert.False(File.Exists(path));
            Assert.False(DeviceKey.Missed(null, opened: false));  // nowhere to count: never made again
        }
        finally { File.Delete(path); }

        const int NteBadKeyset = -2146893802, NteNoKey = -2146893811, NteDeviceNotReady = -2146893776, TpmERetry = -2144860160;
        Assert.True(DeviceKey.Gone(new CryptographicException(NteBadKeyset)));
        Assert.True(DeviceKey.Gone(new CryptographicException(NteNoKey)));
        Assert.True(DeviceKey.Gone(new ObjectDisposedException("key")));
        Assert.False(DeviceKey.Gone(new CryptographicException(NteDeviceNotReady)));  // a busy store: tried again, the key kept
        Assert.False(DeviceKey.Gone(new CryptographicException(TpmERetry)));
        Assert.False(DeviceKey.Gone(new TimeoutException()));
    }

    [Fact]
    public void AStoreThatCannotSayWhetherItKeepsTheKeyIsAMissAndAStoreThePcLacksIsSkipped()
    {
        var name = "HunterResurgence.Tests." + Guid.NewGuid().ToString("N");
        var path = Path.Combine(Path.GetTempPath(), $"hr-device-misses-{Guid.NewGuid():N}.txt");
        var soft = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        bool? Busy(string n, CngProvider p) => p == soft ? throw new CryptographicException(-2146893776) : null;  // NTE_DEVICE_NOT_READY
        DeviceKey? made = null;
        try
        {
            Assert.Null(DeviceKey.Open(NullLogger.Instance, name, [soft], path, Busy));
            Assert.Null(DeviceKey.Open(NullLogger.Instance, name, [soft], path, Busy));
            Assert.False(CngKey.Exists(name, soft));  // never a new key over one the store may keep
            made = DeviceKey.Open(NullLogger.Instance, name, [soft], path, Busy);  // the third start in a row
            Assert.NotNull(made);
            Assert.True(CngKey.Exists(name, soft));
            made.Delete();
            made.Dispose();
            made = DeviceKey.Open(NullLogger.Instance, name, [new CngProvider("HunterResurgence.Tests.NoSuchStore"), soft], path);  // a store this PC lacks: the next one, at once
            Assert.Equal("soft", made?.Kind);
        }
        finally
        {
            made?.Delete();
            made?.Dispose();
            File.Delete(path);
        }
    }

    /// <summary><see cref="DeviceKey.Kept(string, CngProvider, Func{string, int}, Func{int})"/> on a PC whose TPM store is not ready and whose TBS answers <paramref name="tbs"/>; the software store is the real one.</summary>
    static Func<string, CngProvider, bool?> NotReadyTpm(Func<int> tbs) => (name, provider) =>
        DeviceKey.Kept(name, provider, store => store == CngProvider.MicrosoftSoftwareKeyStorageProvider.Provider ? 0 : DeviceKey.NteDeviceNotReady, tbs);

    static readonly CngProvider[] TpmThenSoftware = [new("Microsoft Platform Crypto Provider"), CngProvider.MicrosoftSoftwareKeyStorageProvider];

    [Fact]
    public void APcWithoutATpmGetsItsSoftwareKeyAtTheFirstStartAndKeepsIt()
    {
        var name = "HunterResurgence.Tests." + Guid.NewGuid().ToString("N");
        var path = Path.Combine(Path.GetTempPath(), $"hr-device-misses-{Guid.NewGuid():N}.txt");
        DeviceKey? made = null;
        try
        {
            made = DeviceKey.Open(NullLogger.Instance, name, TpmThenSoftware, path, NotReadyTpm(() => DeviceKey.TbsTpmNotFound));
            Assert.Equal("soft", made?.Kind);
            Assert.False(File.Exists(path));  // no missed start
            using var again = DeviceKey.Open(NullLogger.Instance, name, TpmThenSoftware, path, NotReadyTpm(() => DeviceKey.TbsTpmNotFound));
            Assert.Equal(made!.Jwk, again?.Jwk);
        }
        finally
        {
            made?.Delete();
            made?.Dispose();
            File.Delete(path);
        }
    }

    [Fact]
    public void ATpmStoreThatIsNotReadyWithoutTbsSayingThereIsNoTpmIsBusyAndNoSoftwareKeyIsMade()
    {
        var name = "HunterResurgence.Tests." + Guid.NewGuid().ToString("N");
        const int TbsSuccess = 0, TbsInternalError = -2144845823;  // TBS_E_INTERNAL_ERROR
        Func<int>[] answers = [() => TbsSuccess, () => TbsInternalError, () => throw new DllNotFoundException("tbs.dll")];
        foreach (var tbs in answers)
        {
            var path = Path.Combine(Path.GetTempPath(), $"hr-device-misses-{Guid.NewGuid():N}.txt");
            try
            {
                Assert.Null(DeviceKey.Open(NullLogger.Instance, name, TpmThenSoftware, path, NotReadyTpm(tbs)));
                Assert.False(CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider));  // the TPM may hold the player's key
                Assert.Equal("1", File.ReadAllText(path));
            }
            finally { File.Delete(path); }
        }
    }

    /// <summary>The server's device routes as the launcher sees them; every other request is recorded with its cookie.</summary>
    sealed class Server : HttpMessageHandler
    {
        public readonly List<string> Seen = [];
        public string? BoundTo;  // the session's key
        public bool Refuse, Off, Down, Challenge;
        public (int Status, string Body)? Answer;  // what every device route answers instead
        int proofs;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var cookie = string.Join("; ", request.Headers.TryGetValues("Cookie", out var c) ? c : []);
            lock (Seen) Seen.Add($"{path} {cookie}");
            if (!path.StartsWith("/auth/device/", StringComparison.Ordinal)) return Json(200, "{}");
            if (Down) throw new HttpRequestException("no network");
            if (Challenge) return Json(403, "<html>a proxy's challenge</html>");
            if (Off) return Json(404, """{"status":"off"}""");
            if (Answer is var (status, body)) return Json(status, body);
            Assert.Equal(("launcher", "HunterResurgence-Launcher/9.9.9"), (request.Headers.GetValues("X-Requested-With").Single(), request.Headers.UserAgent.ToString()));  // rule D holds the session to the launcher's User-Agent
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            if (form["sig"] is not { } sig) return Json(200, """{"nonce":"n1"}""");
            Assert.True(Verifies(form["key"]!, "hr-device\n" + form["nonce"], sig));
            Assert.Equal("soft", form["kind"]);
            if (path == "/auth/device/refresh" && BoundTo != form["key"]) return Json(409, """{"status":"bind"}""");
            if (path == "/auth/device/bind" && BoundTo is not null && BoundTo != form["key"] && Refuse) return Json(409, """{"status":"refused"}""");
            BoundTo = form["key"];
            return Json(200, $$"""{"status":"ok","bound":"proof{{++proofs}}","expires":900}""");
        }

        static HttpResponseMessage Json(int status, string body) => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    static DeviceKey Ephemeral() => new(CngKey.Create(CngAlgorithm.ECDsaP256), "soft");  // nothing kept

    sealed class Fixture : IDisposable
    {
        public readonly DeviceKey? Key;
        public readonly List<DeviceKey> Made = [];
        public readonly Server Server = new();
        public readonly DeviceProof Proof;
        public long Ticks = 1000;
        readonly HttpClient http;

        public Fixture(bool withKey = true, Func<DeviceKey?>? open = null)
        {
            Key = withKey ? Ephemeral() : null;
            var keys = new DeviceKeySource(open ?? (() => Key), _ =>
            {
                var made = Ephemeral();
                lock (Made) Made.Add(made);
                return made;
            });
            Proof = new DeviceProof(keys, NullLogger.Instance, () => Ticks);
            http = new HttpClient(new DeviceProofHandler(Proof) { InnerHandler = Server }) { BaseAddress = new Uri("http://server.test") };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("HunterResurgence-Launcher/9.9.9");
        }

        /// <summary>A request and what the server saw of it; the proof fetch it started is over when it returns.</summary>
        public async Task<string> Get(string path = "/auth/me", string session = "s1")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (session != "") request.Headers.Add("Cookie", $"{ServerSessionApi.Cookie}={session}");
            (await http.SendAsync(request, TestContext.Current.CancellationToken)).Dispose();
            await Proof.Fetched;
            lock (Server.Seen) return Server.Seen.Last(s => s.StartsWith(path + " ", StringComparison.Ordinal));
        }

        public void Minutes(double minutes) => Ticks += (long)TimeSpan.FromMinutes(minutes).TotalMilliseconds;

        public string[] Device() { lock (Server.Seen) return [.. Server.Seen.Where(s => s.StartsWith("/auth/device/", StringComparison.Ordinal)).Select(s => s.Split(' ')[0])]; }

        public void Dispose()
        {
            http.Dispose();
            Key?.Dispose();
            foreach (var k in Made) k.Dispose();
        }
    }

    [Fact]
    public async Task TheFirstRequestGoesAtOnceWithPendingWhileTheSessionIsBoundAndTheNextOnesCarryTheProof()
    {
        using var f = new Fixture();
        Assert.Equal("/auth/me hr_session=s1; hr_bound=pending", await f.Get());  // never held up, never bare: the server counts `pending` for neither side of rule E
        Assert.Equal(["/auth/device/refresh", "/auth/device/refresh", "/auth/device/bind"], f.Device());  // a nonce, refused for an unbound session, the same signed nonce to bind
        Assert.Equal("/account/inventory hr_session=s1; hr_bound=proof1", await f.Get("/account/inventory"));
        Assert.Equal(3, f.Device().Length);  // the proof is good for 10 minutes: no new one
        Assert.Equal("/hunters ", await f.Get("/hunters", ""));  // without the session cookie: nothing added, nothing asked
        Assert.Equal(3, f.Device().Length);
    }

    [Fact]
    public async Task AfterTenMinutesOrASleepTheLastProofGoesOnWhileANewOneIsFetched()
    {
        using var f = new Fixture();
        f.Server.BoundTo = f.Key!.Jwk;  // bound at the sign-in's exchange
        await f.Get();
        Assert.Equal(["/auth/device/refresh", "/auth/device/refresh"], f.Device());
        f.Ticks += (long)DeviceProof.Every.TotalMilliseconds - 1;
        Assert.EndsWith("hr_bound=proof1", await f.Get());
        Assert.Equal(2, f.Device().Length);
        f.Ticks += 1 + (long)TimeSpan.FromHours(8).TotalMilliseconds;  // the PC slept for the night: the tick count went on
        Assert.EndsWith("hr_bound=proof1", await f.Get());  // run out: the server counts it for neither side
        Assert.EndsWith("hr_bound=proof2", await f.Get());
        Assert.Equal(4, f.Device().Length);
        Assert.EndsWith("hr_bound=pending", await f.Get(session: "s2"));  // a new sign-in: its own proof
        Assert.EndsWith("hr_bound=proof3", await f.Get(session: "s2"));
    }

    [Fact]
    public async Task AFailedFetchKeepsTheLastProofAndTriesAgainAfterOneTwoAndFourMinutes()
    {
        using var f = new Fixture();
        f.Server.BoundTo = f.Key!.Jwk;
        await f.Get();
        f.Minutes(11);  // after a wake, the network not back yet
        f.Server.Down = true;
        Assert.Equal("/account/inventory hr_session=s1; hr_bound=proof1", await f.Get("/account/inventory"));  // the request goes, with the last proof
        f.Server.Down = false;
        f.Server.Challenge = true;  // then a proxy's challenge page
        foreach (var wait in new[] { 1, 2, 4 })
        {
            var asked = f.Device().Length;
            f.Minutes(wait - 0.1);
            Assert.EndsWith("hr_bound=proof1", await f.Get());
            Assert.Equal(asked, f.Device().Length);  // not yet
            f.Minutes(0.1);
            Assert.EndsWith("hr_bound=proof1", await f.Get());
            Assert.Equal(asked + 1, f.Device().Length);
        }
        f.Server.Challenge = false;
        f.Minutes(8);
        Assert.EndsWith("hr_bound=proof1", await f.Get());
        Assert.EndsWith("hr_bound=proof2", await f.Get());
    }

    [Theory]
    [InlineData(404, "")]  // a server restarting: the route misses
    [InlineData(404, "<html>not found</html>")]
    [InlineData(404, """{"status":"unknown"}""")]
    [InlineData(500, "")]
    [InlineData(503, """{"status":"off"}""")]
    public async Task AnAnswerThatDoesNotSayOffIsAskedAgainAMinuteLaterAndTheProofStaysLive(int status, string body)
    {
        using var f = new Fixture();
        f.Server.BoundTo = f.Key!.Jwk;
        await f.Get();
        f.Minutes(10);
        f.Server.Answer = (status, body);
        Assert.EndsWith("hr_bound=proof1", await f.Get());
        f.Server.Answer = null;
        f.Minutes(1);  // 11 minutes after the last proof, which lives 15
        await f.Get();
        Assert.EndsWith("hr_bound=proof2", await f.Get());
    }

    [Fact]
    public async Task ARefusedKeyIsAskedAgainADayLaterAndBindingOffOrNoKeyAnHourLaterWithPendingMeanwhile()
    {
        using var refused = new Fixture();
        (refused.Server.BoundTo, refused.Server.Refuse) = (Ephemeral().Jwk, true);  // the session's key is another PC's
        Assert.EndsWith("hr_bound=pending", await refused.Get());
        refused.Minutes(23 * 60);
        Assert.EndsWith("hr_bound=pending", await refused.Get());
        Assert.Equal(3, refused.Device().Length);  // no loop: the server alerts once a day at most anyway
        refused.Minutes(61);
        await refused.Get();
        Assert.Equal(6, refused.Device().Length);

        using var off = new Fixture();
        off.Server.Off = true;
        Assert.EndsWith("hr_bound=pending", await off.Get());
        off.Minutes(59);
        Assert.EndsWith("hr_bound=pending", await off.Get());
        Assert.Single(off.Device());
        off.Minutes(1);
        await off.Get();
        Assert.Equal(2, off.Device().Length);

        using var none = new Fixture(withKey: false);  // Wine, or a PC whose stores keep no key
        Assert.EndsWith("hr_bound=pending", await none.Get());
        none.Minutes(59);
        Assert.EndsWith("hr_bound=pending", await none.Get());
        Assert.Single(none.Device());

        using var broken = new Fixture(open: () => throw new CryptographicException("the store failed"));  // a failed open is no key, not a failed task
        Assert.EndsWith("hr_bound=pending", await broken.Get());
        Assert.Single(broken.Device());
    }

    [Fact]
    public async Task AKeyThatCannotSignThreeTimesInARowIsMadeAgainOnceAndTheSessionBoundToTheNewOne()
    {
        using var f = new Fixture();
        f.Server.BoundTo = f.Key!.Jwk;
        await f.Get();
        f.Key.Dispose();  // the key is gone under its handle, as after a TPM reset
        foreach (var wait in new[] { 11.0, 1, 2 })
        {
            f.Minutes(wait);
            Assert.EndsWith("hr_bound=proof1", await f.Get());
        }
        var made = Assert.Single(f.Made);
        f.Minutes(4);
        Assert.EndsWith("hr_bound=proof1", await f.Get());
        Assert.Equal(made.Jwk, f.Server.BoundTo);  // refresh said bind, the bind took the new key
        Assert.EndsWith("hr_bound=proof2", await f.Get());
        Assert.Single(f.Made);
    }
}
