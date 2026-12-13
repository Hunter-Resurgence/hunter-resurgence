using System.Buffers.Text;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>The launcher's device key (docs/launcher.md#device-key): one key per Windows user that cannot be exported, ECDSA P-256 in the PC's TPM (Microsoft Platform Crypto Provider), RSA-2048 there when the TPM has no ECC,
/// else ECDSA P-256 in the Microsoft Software Key Storage Provider. A key counts only when it can be opened again after it was made (Wine makes keys it does not keep): without one the launcher binds nothing and its session works
/// unbound, as an older launcher's. The server keeps only the public key's thumbprint.</summary>
public sealed class DeviceKey : IDisposable
{
    public const string DefaultName = "HunterResurgence.Device";
    static readonly CngProvider Platform = new("Microsoft Platform Crypto Provider");

    readonly CngKey key;

    /// <summary>`tpm` (the Platform Crypto Provider) or `soft`.</summary>
    public string Kind { get; }

    /// <summary>The public key as a JWK (EC: `crv`, `kty`, `x`, `y`; RSA: `e`, `kty`, `n`).</summary>
    public string Jwk { get; }

    internal DeviceKey(CngKey key, string kind)
    {
        (this.key, Kind) = (key, kind);
        if (key.AlgorithmGroup == CngAlgorithmGroup.Rsa)
        {
            using var rsa = new RSACng(key);
            var p = rsa.ExportParameters(false);
            Jwk = new JsonObject { ["e"] = Base64Url.EncodeToString(p.Exponent), ["kty"] = "RSA", ["n"] = Base64Url.EncodeToString(p.Modulus) }.ToJsonString();
        }
        else
        {
            using var ec = new ECDsaCng(key);
            var p = ec.ExportParameters(false);
            Jwk = new JsonObject { ["crv"] = "P-256", ["kty"] = "EC", ["x"] = Base64Url.EncodeToString(p.Q.X), ["y"] = Base64Url.EncodeToString(p.Q.Y) }.ToJsonString();
        }
    }

    /// <summary>The signature of <paramref name="text"/> (SHA-256; ECDSA as r and s, RSA as PKCS #1 v1.5), base64url.</summary>
    public string Sign(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        if (key.AlgorithmGroup == CngAlgorithmGroup.Rsa)
        {
            using var rsa = new RSACng(key);
            return Base64Url.EncodeToString(rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        using var ec = new ECDsaCng(key);
        return Base64Url.EncodeToString(ec.SignData(data, HashAlgorithmName.SHA256));
    }

    /// <summary>Removes the key from its store (the tests' own keys only).</summary>
    public void Delete() => key.Delete();

    public void Dispose() => key.Dispose();

    /// <summary>The Windows user's key named <paramref name="name"/>: the one kept in <paramref name="providers"/> (default: the TPM's, then the software one), else a new one in the first that makes one and keeps it; null when none does.</summary>
    public static DeviceKey? Open(ILogger log, string name = DefaultName, IReadOnlyList<CngProvider>? providers = null)
    {
        providers ??= [Platform, CngProvider.MicrosoftSoftwareKeyStorageProvider];
        foreach (var provider in providers)
            if (Existing(name, provider) is { } kept) return kept;
        foreach (var provider in providers)
            foreach (var algorithm in provider == Platform ? new[] { CngAlgorithm.ECDsaP256, CngAlgorithm.Rsa } : [CngAlgorithm.ECDsaP256])
            {
                try
                {
                    var made = new CngKeyCreationParameters { Provider = provider, ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing, KeyCreationOptions = CngKeyCreationOptions.OverwriteExistingKey };
                    if (algorithm == CngAlgorithm.Rsa) made.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
                    CngKey.Create(algorithm, name, made).Dispose();
                }
                catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
                {
                    log.LogInformation("Device key: {Provider} made no {Algorithm} key ({Error})", provider.Provider, algorithm.Algorithm, e.HResult);
                    continue;
                }
                if (Existing(name, provider) is { } key)
                {
                    log.LogInformation("Device key: made ({Kind}, {Algorithm})", key.Kind, algorithm.Algorithm);
                    return key;
                }
                log.LogInformation("Device key: {Provider} did not keep the key it made", provider.Provider);
            }
        log.LogWarning("Device key: none on this PC, the session stays unbound");
        return null;
    }

    static DeviceKey? Existing(string name, CngProvider provider)
    {
        CngKey? key = null;
        try
        {
            if (!CngKey.Exists(name, provider)) return null;
            key = CngKey.Open(name, provider);
            if (key.AlgorithmGroup != CngAlgorithmGroup.ECDsa && key.AlgorithmGroup != CngAlgorithmGroup.Rsa) { key.Dispose(); return null; }
            return new(key, provider == Platform ? "tpm" : "soft");
        }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
        {
            key?.Dispose();
            return null;
        }
    }
}

/// <summary>The proof of the device key the launcher's session carries (docs/launcher.md#device-key): the cookie <c>hr_bound</c> on every request with the session cookie, fetched from the server (<c>/auth/device/refresh</c>, a nonce signed
/// with the key; <c>/auth/device/bind</c> once for a session that has no key or lost its key) before the first such request and again before the first one 10 minutes later. The age is the tick count, which goes on while the PC sleeps,
/// so after a wake the proof is fetched again before anything else goes out; the PC's clock is never read. A request that would go without a proof it needs fails as a network error instead (the server's rule E revokes a session seen
/// with and without its proof); one goes without only when the launcher has no key, the server binds nothing (404) or refused the key.</summary>
/// <param name="key">The device key (null: none on this PC).</param>
/// <param name="ticks">Milliseconds that go on through sleep (<see cref="Environment.TickCount64"/>; the tests pass theirs).</param>
public sealed class DeviceProof(Func<Task<DeviceKey?>> key, ILogger log, Func<long>? ticks = null)
{
    public const string Cookie = "hr_bound";

    /// <summary>A proof is fetched again after this long (the server's lives 15 minutes).</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(10);

    readonly Func<long> ticks = ticks ?? (() => Environment.TickCount64);
    readonly SemaphoreSlim one = new(1, 1);
    (string Session, string? Proof, long Next)? held;

    public Func<Task<DeviceKey?>> Key => key;

    /// <summary>The proof to send with <paramref name="session"/> (null: none), fetched first when it is due. <paramref name="send"/> sends the key's own requests past the proof; <paramref name="like"/> is the request they copy the address and User-Agent of.</summary>
    internal async Task<string?> For(string session, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, HttpRequestMessage like, CancellationToken ct)
    {
        if (held is { } h && h.Session == session && ticks() < h.Next) return h.Proof;
        await one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (held is { } again && again.Session == session && ticks() < again.Next) return again.Proof;
            var proof = await Fetch(session, send, like, ct).ConfigureAwait(false);
            held = (session, proof, ticks() + (long)Every.TotalMilliseconds);
            return proof;
        }
        finally { one.Release(); }
    }

    /// <summary>A new proof, or null when there is none to have (no key, binding off, the session ended, the key refused). A network failure or a server error throws: the request it was for fails with it.</summary>
    async Task<string?> Fetch(string session, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, HttpRequestMessage like, CancellationToken ct)
    {
        async Task<(HttpStatusCode Status, JsonNode? Body)> Post(string path, Dictionary<string, string> form)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(like.RequestUri!, path)) { Content = new FormUrlEncodedContent(form) };
            request.Headers.TryAddWithoutValidation("Cookie", $"{ServerSessionApi.Cookie}={session}");
            request.Headers.Add("X-Requested-With", "launcher");
            foreach (var agent in like.Headers.UserAgent) request.Headers.UserAgent.Add(agent);  // the launcher's User-Agent: its session is held to it (rule D)
            if (like.Headers.Host is { } host) request.Headers.Host = host;
            using var response = await send(request, ct).ConfigureAwait(false);
            if ((int)response.StatusCode >= 500) throw new HttpRequestException($"device key: the server answered {(int)response.StatusCode}", null, response.StatusCode);  // a proxy's error page: as a network failure
            JsonNode? body = null;
            try { body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
            catch (JsonException) { }
            return (response.StatusCode, body);
        }
        var (status, asked) = await Post("/auth/device/refresh", []).ConfigureAwait(false);
        if (status != HttpStatusCode.OK || (string?)asked?["nonce"] is not { } nonce)
        {
            log.LogInformation("Device key: no proof, the server answered {Status}", (int)status);  // 404: binding off or an older server; 401: the session ended
            return null;
        }
        if (await key().ConfigureAwait(false) is not { } k) return null;  // opened only once the server asks for it
        string sig;
        try { sig = await Task.Run(() => k.Sign("hr-device\n" + nonce), ct).ConfigureAwait(false); }
        catch (CryptographicException e)  // the key store failed (a busy or reset TPM): this request goes without, the next one tries again in 10 minutes
        {
            log.LogWarning("Device key: signing failed ({Error})", e.HResult);
            return null;
        }
        var form = new Dictionary<string, string> { ["key"] = k.Jwk, ["kind"] = k.Kind, ["nonce"] = nonce, ["sig"] = sig };
        var (got, body) = await Post("/auth/device/refresh", form).ConfigureAwait(false);
        if (got == HttpStatusCode.Conflict && (string?)body?["status"] == "bind")
        {
            (got, body) = await Post("/auth/device/bind", form).ConfigureAwait(false);
            log.LogInformation("Device key: session bound ({Status})", (int)got);
        }
        if (got == HttpStatusCode.OK && (string?)body?["bound"] is { } proof) return proof;
        log.LogWarning("Device key: no proof, the server answered {Status} {Reason}", (int)got, (string?)body?["status"]);  // refused: another key holds the session, it goes on without a proof
        return null;
    }
}

/// <summary>Adds the device key's proof (<see cref="DeviceProof"/>) to every request that carries the session cookie.</summary>
public sealed class DeviceProofHandler(DeviceProof proof) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var prefix = ServerSessionApi.Cookie + "=";
        if (request.Headers.TryGetValues("Cookie", out var values) && string.Join("; ", values) is var cookies
            && cookies.Split(';').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith(prefix, StringComparison.Ordinal)) is { } session
            && await proof.For(session[prefix.Length..], (m, t) => base.SendAsync(m, t), request, cancel).ConfigureAwait(false) is { } bound)
        {
            request.Headers.Remove("Cookie");
            request.Headers.TryAddWithoutValidation("Cookie", $"{cookies}; {DeviceProof.Cookie}={bound}");
        }
        return await base.SendAsync(request, cancel).ConfigureAwait(false);
    }
}
