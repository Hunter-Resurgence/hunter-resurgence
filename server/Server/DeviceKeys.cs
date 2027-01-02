// The launcher's device key (#1761, docs/server/sign-in.md#device-key): the launcher keeps one key per Windows user that cannot leave the PC, and its session is bound to the key's thumbprint. Every 10 minutes it signs a nonce of
// this server and gets a proof (`hr_bound`, a cookie) that the session guard looks for on each request of the bound session: a copied session cookie has no key behind it. The nonce and the proof are HMACs of the server's
// own time and secret, never of the PC's clock, and nothing of them is stored. The rules that act on a missing proof are the guard's (🔑, rule E).
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public static class DeviceKeys
{
    /// <summary>The proof's cookie: the launcher adds it to every request that carries its session.</summary>
    public const string Cookie = "hr_bound";

    /// <summary>A proof lives this long (the launcher asks every 10 minutes), a nonce this long, a device key row this long after its last use.</summary>
    public const int ProofSeconds = 900, NonceSeconds = 120, DeviceDays = 90;

    /// <summary>A session whose key is lost is bound to the new one at most once in this many days; another key within them is refused (and the session left to rule E).</summary>
    public const int RekeyDays = 30;

    /// <summary>What a request of a bound session carries: no `hr_bound` cookie at all; one that is not a live proof of this session and key (run out after a sleep, the launcher's `pending` before its first proof of a run,
    /// anything else); a live proof. Only None and Valid are the two sides of rule E: a launcher sends the cookie on every request, so a real one is never None.</summary>
    public enum Proof { None, Stale, Valid }

    /// <summary>A public key the server takes: EC P-256 (ES256) or RSA of 2048 to 4096 bits (RS256), with its RFC 7638 thumbprint.</summary>
    public sealed record Key(string Jkt, ECParameters? Ec, RSAParameters? Rsa);

    /// <summary>The public JWK <paramref name="json"/> as a <see cref="Key"/>; null for anything else (a bad or other kind of key).</summary>
    public static Key? Parse(string? json)
    {
        try
        {
            if (json is not { Length: > 0 and < 2048 } || JsonNode.Parse(json) is not JsonObject jwk) return null;
            switch ((string?)jwk["kty"])
            {
                case "EC" when (string?)jwk["crv"] == "P-256" && Bytes(jwk["x"]) is { Length: 32 } x && Bytes(jwk["y"]) is { Length: 32 } y:
                    return new(Thumbprint($$"""{"crv":"P-256","kty":"EC","x":"{{B64(x)}}","y":"{{B64(y)}}"}"""), new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } }, null);
                case "RSA" when Bytes(jwk["n"]) is { Length: >= 256 and <= 512 } n && n[0] != 0 && (n.Length > 256 || n[0] >= 128) && Bytes(jwk["e"]) is { Length: >= 1 and <= 4 } e && e[0] != 0:  // 2048 bits at least
                    return new(Thumbprint($$"""{"e":"{{B64(e)}}","kty":"RSA","n":"{{B64(n)}}"}"""), null, new RSAParameters { Modulus = n, Exponent = e });
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { }
        return null;
    }

    static byte[]? Bytes(JsonNode? node) => (string?)node is { Length: > 0 and <= 700 } s ? Base64Url.DecodeFromChars(s) : null;

    static string B64(byte[] bytes) => Base64Url.EncodeToString(bytes);

    /// <summary>RFC 7638: SHA-256 of the key's required members in their canonical JSON, base64url.</summary>
    public static string Thumbprint(string canonical) => B64(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

    /// <summary>Whether <paramref name="sig"/> (base64url; ES256 as r and s, RS256 as PKCS #1 v1.5) signs <paramref name="text"/> with the key.</summary>
    public static bool Verify(Key key, string text, string? sig)
    {
        try
        {
            if (sig is not { Length: > 0 and <= 700 }) return false;
            var (data, signature) = (Encoding.UTF8.GetBytes(text), Base64Url.DecodeFromChars(sig));
            if (key.Ec is { } ec)
            {
                using var e = ECDsa.Create(ec);
                return signature.Length == 64 && e.VerifyData(data, signature, HashAlgorithmName.SHA256);
            }
            using var r = RSA.Create(key.Rsa!.Value);
            return r.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return false; }
    }

    /// <summary>What the launcher signs: at the sign-in the one-time code of the exchange, later a nonce of <see cref="Nonce"/>.</summary>
    public static string ExchangeText(string code) => "hr-exchange\n" + code;
    public static string NonceText(string nonce) => "hr-device\n" + nonce;

    /// <summary>The kind the launcher says its key is: `tpm` or, for anything else, `soft`.</summary>
    public static string Kind(string? kind) => kind == "tpm" ? "tpm" : "soft";

    /// <summary>When the live proof <paramref name="proof"/> runs out (Unix seconds).</summary>
    public static long Expiry(string? proof) => long.TryParse(proof?.Split('.')[0], out var expires) ? expires : 0;

    static string Mac(Store store, string text) => B64(HMACSHA256.HashData(HMACSHA256.HashData(store.JwtKey, "device proof"u8), Encoding.UTF8.GetBytes(text)))[..32];

    /// <summary>This run of the server: a nonce is good only in the run that made it, which alone remembers the nonces already used (a restart forgets them).</summary>
    static readonly string Run = B64(RandomNumberGenerator.GetBytes(12));

    /// <summary>A nonce for the session <paramref name="hash"/>, good for <see cref="NonceSeconds"/> in this run of the server: `&lt;random&gt;.&lt;expiry&gt;.&lt;HMAC&gt;`, a new one at every ask.</summary>
    public static string Nonce(Store store, string hash, long now)
    {
        var salt = B64(RandomNumberGenerator.GetBytes(12));
        return $"{salt}.{Signed(store, $"nonce|{hash}|{salt}|{Run}", now + NonceSeconds)}";
    }

    /// <summary>A proof of the session <paramref name="hash"/> and its key <paramref name="jkt"/>, good for <see cref="ProofSeconds"/>.</summary>
    public static string ProofOf(Store store, string hash, string jkt, long now) => Signed(store, $"bound|{hash}|{jkt}", now + ProofSeconds);

    static string Signed(Store store, string what, long expires) => $"{expires}.{Mac(store, $"{what}|{expires}")}";

    /// <summary>Null when <paramref name="value"/> is not one this server signed for <paramref name="what"/>, else whether it is still live.</summary>
    static bool? Live(Store store, string? value, string what, long now)
    {
        if (value?.Split('.') is not [var exp, var mac] || !long.TryParse(exp, out var expires)
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(mac), Encoding.ASCII.GetBytes(Mac(store, $"{what}|{expires}")))) return null;
        return expires > now;
    }

    public static bool NonceOk(Store store, string hash, string? nonce, long now) => nonce?.Split('.', 2) is [var salt, var rest] && Live(store, rest, $"nonce|{hash}|{salt}|{Run}", now) == true;

    /// <summary>The first launcher that sends `hr_bound` (the device key). An older one never does, so its requests on a session a newer one bound (the same `session.dat`, before or after an update) count for neither side of rule E: a
    /// player who switches launchers is never revoked, at the price that a copier naming an older launcher in its User-Agent is not either. Change it only with the release that ships the key: too low revokes a player who goes back from the key's launcher to one at or above this number that has no key; too high only leaves the first key launchers outside rule E.</summary>
    public static readonly Version FirstLauncher = new(0, 68, 0);

    /// <summary>What a request of a bound session carries: <see cref="Proof.None"/> only without `hr_bound` from a launcher at least <see cref="FirstLauncher"/> or from no launcher at all (curl, a script).</summary>
    public static Proof Check(Store store, string? proof, string hash, string jkt, long now, string? agent = null) =>
        proof is null ? StatsApi.LauncherOf(agent) is null || StatsApi.LauncherAtLeast(agent, FirstLauncher) ? Proof.None : Proof.Stale
        : Live(store, proof, $"bound|{hash}|{jkt}", now) == true ? Proof.Valid : Proof.Stale;

    static Reply Json(int status, JsonObject body) =>
        new(status, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff")], Py.DumpBytes(body), "auth");

    /// <summary>The key a sign-in's exchange carries (form `key`, `kind`, `sig` over <see cref="ExchangeText"/>): null when there is none or it is not good; the session is then unbound, as an older launcher's.</summary>
    public static Key? AtExchange(string code, string? jwk, string? sig) => Parse(jwk) is { } key && Verify(key, ExchangeText(code), sig) ? key : null;

    /// <summary>A banned PC (<see cref="DeviceBans"/>) showed its key for <paramref name="account"/>: a log line and, for an account that is not banned itself, one alert per account, key and ban (<paramref name="since"/>: when the key was banned; kept in memory: a restart tells it once more).</summary>
    public static void Refused(State state, long account, string jkt, string kind, long since, SessionGuard.Evidence evidence)
    {
        state.Guard.Log($"device ban: account {account} refused, device key {DeviceBans.Short(jkt)} is banned");
        if (state.Store.OwnBan(account)) return;
        var once = $"banned device {account} {jkt} {since}";
        if (state.Guard.Once(once, int.MaxValue) && !state.Guard.Raise(account, "\U0001F6AB", "Refused on a banned PC", e: evidence, fields: [("key", $"{DeviceBans.Short(jkt)} ({kind})")]))
            state.Guard.Forget(once);  // the alerts' limit held it back: the next refusal tells it
    }

    /// <summary>The 👥 alert when another account used the key the account has just bound a session to (a sign-in or a bind, after its write committed; not every refresh).</summary>
    public static void Shared(State state, long account, string jkt, string kind, long now)
    {
        if (state.Store.OthersOnDevice(account, jkt, now) is { Count: > 0 } others)
        {
            state.Guard.Log($"session guard: account {account}, device key {jkt[..8]} also used by account {string.Join(", ", others)}, alert only");
            state.Guard.Raise(account, "\U0001F465", "Two accounts on one device", fields: [("other accounts", string.Join(", ", others)), ("key", kind)]);
        }
    }

    /// <summary>The sessions that can be bound: an `app` session, and one made before the kinds (#1761) that no website page ever used (a website's session shows the browser the website forwards, which the guard records) and
    /// that now asks with a launcher User-Agent of <see cref="FirstLauncher"/> or later: a launcher's own `session.dat` from before #1772. A website cookie that a copier presents is one the owner's browser has used.
    /// Known gap, accepted: a website session from before the kinds that the website has not served since (every such one while `website_peers` is unset) can be bound by a copier who sends a launcher User-Agent. He gains nothing by it,
    /// and the session is then held to rules D and E.</summary>
    static bool Bindable(Store.WebSession s, string? agent) => s.Kind == "app" || s.Kind is null && s.Browser is null && StatsApi.LauncherAtLeast(agent, FirstLauncher);

    /// <summary>`POST /auth/device/refresh` (<paramref name="bind"/> false) and `POST /auth/device/bind` (true), with the session cookie. Without `sig`: `{nonce}`. With the session's key (form `key`, `kind`, `nonce`, `sig` over
    /// <see cref="NonceText"/>): `{status: ok, bound, expires}`, the proof and its seconds. Refresh with another key than the bound one: 409 `{status: bind}` (the nonce is not spent); an unbound session is bound by either route. Bind: an
    /// unbound session takes the key; one bound to another key takes the new one at most once in <see cref="RekeyDays"/> days with the 🔑 alert, else 409 `{status: refused}` and the alert (once a day for the session). A session made before the
    /// kinds takes the key as an app's and becomes one (<see cref="Bindable"/>). 404 `{status: off}` while `session_bind` is off and for a session that cannot be bound (a website cookie is never bound); 400 `{status: invalid}` for a
    /// bad key, nonce or signature.</summary>
    public static Reply Device(State state, Req r, bool bind)
    {
        if (!SignIn.OwnPost(r)) return Json(400, new() { ["status"] = "invalid" });
        if (!state.Guard.Modes.Bind) return Json(404, new() { ["status"] = "off" });
        if (SignIn.CookieOf(r, SignIn.SessionCookie) is not { } cookie) return Json(401, new() { ["status"] = "signed_out" });
        if (state.Store.FindWebSession(cookie) is not { } s)
            return state.Store.LockedSession(cookie) ? Json(403, new() { ["status"] = "locked" }) : Json(401, new() { ["status"] = "signed_out" });  // the session stays for /auth/me to end with `locked`
        if (!Bindable(s, r.Header("User-Agent")))
        {
            // a launcher asking about a session with no kind that the website served: its own old session, once a copier loaded one website page with the stolen cookie (it stays unbound and its launcher gets this 404 for good), or a website session
            if (s.Kind is null && s.Browser is not null && StatsApi.LauncherAtLeast(r.Header("User-Agent"), FirstLauncher))
            {
                state.Guard.Log($"session guard: account {s.Account}, session {s.Hash[..8]}, a launcher asks to bind a session without a kind that the website served, not bound");
                if (state.Guard.Once("key website " + s.Hash, 86400))
                    state.Guard.Raise(s.Account, "\U0001F511", "Launcher asks to bind a session the website served", s.Created, new SessionGuard.Evidence(r.Method + " " + r.Path, r.Ip, r.Country, r.Asn, Launcher: StatsApi.LauncherOf(r.Header("User-Agent"))), [("browser", s.Label), ("now", "not bound: a copied launcher cookie used on the website, or a website session")]);
            }
            return Json(404, new() { ["status"] = "off" });
        }
        var (now, store) = ((long)state.Clock(), state.Store);
        var form = Py.ParseQs(Encoding.UTF8.GetString(r.Body));
        string? F(string k) => form.TryGetValue(k, out var v) ? v[0] : null;
        if (F("sig") is not { } sig) return Json(200, new() { ["nonce"] = Nonce(store, s.Hash, now) });
        if (F("nonce") is not { } nonce || !NonceOk(store, s.Hash, nonce, now) || Parse(F("key")) is not { } key || !Verify(key, NonceText(nonce), sig))
            return Json(400, new() { ["status"] = "invalid" });
        var kind = Kind(F("kind"));
        var evidence = new SessionGuard.Evidence(r.Method + " " + r.Path, r.Ip, r.Country, r.Asn, Launcher: StatsApi.LauncherOf(r.Header("User-Agent")));
        if (store.DeviceBannedAt(key.Jkt) is { } since)  // a banned PC: this session ends and is answered as a banned account's is; the account's sessions on other PCs stay
        {
            Refused(state, s.Account, key.Jkt, kind, since, evidence);
            store.DeleteWebSessionHash(s.Hash);
            return Json(401, new() { ["status"] = "signed_out" });
        }
        if (!bind && s.KeyJkt is not null && s.KeyJkt != key.Jkt) return Json(409, new() { ["status"] = "bind" });  // an unbound session binds here, as at /auth/device/bind: the launcher's first fetch of a session made without a key is one request, not a 409 and a bind
        if (!state.Guard.Once("nonce " + nonce, NonceSeconds)) return Json(400, new() { ["status"] = "invalid" });  // a nonce signs once
        var rebind = s.KeyJkt != key.Jkt;
        if (rebind && s.KeyJkt is not null && s.Rekeyed is { } at && now - at < RekeyDays * 86400L)
        {
            state.Guard.Log($"session guard: account {s.Account}, session {s.Hash[..8]}, a second new key within {RekeyDays} days refused");
            if (state.Guard.Once("key refused " + s.Hash, 86400)) state.Guard.Raise(s.Account, "\U0001F511", "Session bound from two devices \u2014 new key refused", s.Created, evidence, [("keys", $"{s.KeyKind} \u2192 {kind}"), ("last new key", $"{DateTimeOffset.FromUnixTimeSeconds(at):u}")]);
            return Json(409, new() { ["status"] = "refused" });
        }
        // the binding and its `devices` row in one write, only while the session is still the account's and bound as read: else (another bind, the purge's unbinding, a deletion or an adoption meanwhile) the launcher asks again later
        if (!store.UseKey(s.Hash, s.Account, s.KeyJkt, key.Jkt, kind, rekey: rebind && s.KeyJkt is not null, now, StatsApi.LauncherOf(r.Header("User-Agent")))) return Json(409, new() { ["status"] = "bind" });
        if (rebind)
        {
            if (s.KeyJkt is not null)
            {
                state.Guard.Log($"session guard: account {s.Account}, session {s.Hash[..8]}, bound to a new key");
                state.Guard.Raise(s.Account, "\U0001F511", "Session bound from two devices \u2014 new key taken (once in 30 days)", s.Created, evidence, [("keys", $"{s.KeyKind} \u2192 {kind}")]);
            }
            Shared(state, s.Account, key.Jkt, kind, now);
        }
        state.Guard.Proved(s.Hash);
        return Json(200, new() { ["status"] = "ok", ["bound"] = ProofOf(store, s.Hash, key.Jkt, now), ["expires"] = ProofSeconds });
    }
}
