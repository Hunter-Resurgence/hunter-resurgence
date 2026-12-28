using System.Buffers.Text;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>The launcher's device key (docs/launcher.md#device-key): one key per Windows user that cannot be exported, ECDSA P-256 in the PC's TPM (Microsoft Platform Crypto Provider), RSA-2048 there when the TPM has no ECC,
/// else ECDSA P-256 in the Microsoft Software Key Storage Provider. A key counts only when it can be opened again after it was made (Wine makes keys it does not keep): without one the launcher binds nothing and its session works
/// unbound, as an older launcher's. A key that is kept is never replaced because its store failed once (a busy TPM): only a key that cannot sign several times in a row is made again (<see cref="DeviceKeySource"/>).
/// The server keeps only the public key's thumbprint.</summary>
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

    /// <summary>Removes the key from its store (a key that cannot sign, before a new one; the tests' own keys).</summary>
    public void Delete() => key.Delete();

    public void Dispose() => key.Dispose();

    static readonly CngProvider[] Providers = [Platform, CngProvider.MicrosoftSoftwareKeyStorageProvider];

    // HRESULTs of a key that is gone for good under its handle (a TPM reset or cleared under it), never of a busy store: NTE_BAD_KEY, NTE_BAD_KEY_STATE, NTE_NO_KEY, NTE_BAD_KEYSET, NTE_INVALID_HANDLE, TPM_20_E_INTEGRITY
    const int NteBadKey = -2146893821, NteBadKeyState = -2146893813, NteNoKey = -2146893811, NteBadKeyset = -2146893802, NteInvalidHandle = -2146893786, Tpm20Integrity = -2144862049;

    /// <summary>Whether a failed signature says the key itself is gone (made again then), not that its store is busy or failed for a while (NTE_DEVICE_NOT_READY, TPM_E_RETRY, a TBS error, anything else: tried again later).</summary>
    public static bool Gone(Exception e) => e is ObjectDisposedException
                                            || e is CryptographicException { HResult: NteBadKey or NteBadKeyState or NteNoKey or NteBadKeyset or NteInvalidHandle or Tpm20Integrity };

    /// <summary>The launch runs in a row in which a kept key did not open before it is made again (a cleared TPM leaves a key that exists but never opens; a busy one opens at a later start).</summary>
    public const int MissRuns = 3;

    /// <summary>The Windows user's key named <paramref name="name"/>: the one kept in <paramref name="providers"/> (default: the TPM's, then the software one) that opens, else a new one in the first that makes one and keeps it; null when none does.
    /// A kept key that does not open (its store busy) is tried twice more and then left for this run: null, never a new key over it, until it has not opened in <see cref="MissRuns"/> runs in a row (counted in the file
    /// <paramref name="misses"/>, a number only; none: never made again). Never throws.</summary>
    public static DeviceKey? Open(ILogger log, string name = DefaultName, IReadOnlyList<CngProvider>? providers = null, string? misses = null) => Open(log, name, providers, misses, Kept);

    /// <summary><see cref="Open(ILogger, string, IReadOnlyList{CngProvider}?, string?)"/> with <paramref name="kept"/> in place of <see cref="Kept(string, CngProvider)"/> (the tests' failing store).</summary>
    internal static DeviceKey? Open(ILogger log, string name, IReadOnlyList<CngProvider>? providers, string? misses, Func<string, CngProvider, bool?> kept)
    {
        try
        {
            providers ??= Providers;
            var stores = providers.ToList();  // a new key is made only in a store this PC has
            var unopened = false;
            foreach (var provider in providers)
            {
                bool? has;
                try { has = kept(name, provider); }
                catch (Exception e)  // the store is there but cannot say (busy): a key it may keep, so none is made over it now
                {
                    log.LogInformation("Device key: {Provider} does not answer ({Error}, HRESULT {Code})", provider.Provider, e.GetType().Name, e.HResult);
                    unopened = true;
                    continue;
                }
                if (has is null)  // a store this PC does not have (no TPM): the next one
                {
                    log.LogInformation("Device key: no {Provider}", provider.Provider);
                    stores.Remove(provider);
                    continue;
                }
                if (has == false) continue;
                for (var tries = 1; tries <= 3; tries++)
                    try
                    {
                        var key = Opened(name, provider);
                        Missed(misses, opened: true);
                        return key;
                    }
                    catch (Exception e)
                    {
                        log.LogInformation("Device key: the kept key in {Provider} does not open ({Error}, HRESULT {Code})", provider.Provider, e.GetType().Name, e.HResult);
                        if (tries < 3) Thread.Sleep(1000);
                    }
                unopened = true;  // a later store's key may open: the one made when this one was lost
            }
            if (!unopened) return Make(log, name, stores, overwrite: false);
            if (!Missed(misses, opened: false))
            {
                log.LogWarning("Device key: the kept key does not open, none this run");
                return null;
            }
            log.LogWarning("Device key: the kept key has not opened in {Runs} runs in a row, a new one is made", MissRuns);
            return Make(log, name, stores, overwrite: true);
        }
        catch (Exception e)
        {
            log.LogWarning("Device key: none ({Error})", e.GetType().Name);
            return null;
        }
    }

    /// <summary>A new key in place of <paramref name="broken"/>, which cannot sign (a TPM reset or cleared under its key): deleted, then made again as <see cref="Open"/> makes one. Null when none is made. Never throws.</summary>
    public static DeviceKey? Renew(ILogger log, DeviceKey broken, string name = DefaultName, IReadOnlyList<CngProvider>? providers = null)
    {
        try
        {
            try { broken.Delete(); }
            catch (Exception e) { log.LogInformation("Device key: the old key was not deleted ({Error})", e.GetType().Name); }
            return Make(log, name, providers ?? Providers, overwrite: true);
        }
        catch (Exception e)
        {
            log.LogWarning("Device key: none ({Error})", e.GetType().Name);
            return null;
        }
    }

    /// <summary>Deletes the key named <paramref name="name"/> from every store of <paramref name="providers"/> (default: both) that keeps one, and makes none (the uninstall when the player deletes the launcher's data). Never throws. Sign out does not call it: the key belongs to the PC, not to the session.</summary>
    public static void Forget(string name, IReadOnlyList<CngProvider>? providers = null)
    {
        foreach (var provider in providers ?? Providers)
            try
            {
                if (Kept(name, provider) != true) continue;
                using var key = CngKey.Open(name, provider, CngKeyOpenOptions.Silent);
                key.Delete();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    // the store's status when it is there but busy: NTE_DEVICE_NOT_READY, TPM_E_RETRY. A PC without a TPM answers the first too (the TPM's store): only then TBS is asked
    internal const int NteDeviceNotReady = -2146893776, TbsTpmNotFound = -2144845809;  // TbsTpmNotFound: TBS_E_TPM_NOT_FOUND
    const int TpmRetry = -2144860160;

    /// <summary>Whether <paramref name="provider"/> keeps a key named <paramref name="name"/>; null when this PC has no such store (no TPM, no ncrypt.dll). Throws when the store is there but busy or cannot say: a key it may keep.</summary>
    static bool? Kept(string name, CngProvider provider) => Kept(name, provider, StoreStatus, TpmInfo);

    /// <summary><see cref="Kept(string, CngProvider)"/> with what Windows answers passed in (the tests' PC without a TPM, or with a busy one): <paramref name="store"/> the status of opening a store, <paramref name="tpm"/> TBS's about the TPM.</summary>
    internal static bool? Kept(string name, CngProvider provider, Func<string, int> store, Func<int> tpm)
    {
        int status;
        try { status = store(provider.Provider); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
        if (status == NteDeviceNotReady && provider == Platform && NoTpm(tpm)) return null;
        if (status is NteDeviceNotReady or TpmRetry) throw new CryptographicException(status);
        return status == 0 ? CngKey.Exists(name, provider, CngKeyOpenOptions.Silent) : null;
    }

    static int StoreStatus(string provider)
    {
        var status = NCryptOpenStorageProvider(out var handle, provider, 0);
        if (status == 0) NCryptFreeObject(handle);
        return status;
    }

    /// <summary>TBS says there is no TPM. Any other answer, or a Windows without TBS, does not: the store counts as busy then.</summary>
    static bool NoTpm(Func<int> tpm)
    {
        try { return tpm() == TbsTpmNotFound; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    static int TpmInfo()
    {
        Span<uint> info = stackalloc uint[4];  // TPM_DEVICE_INFO, not read
        return Tbsi_GetDeviceInfo(4 * sizeof(uint), ref info[0]);
    }

    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)] static extern int NCryptOpenStorageProvider(out nint provider, string name, int flags);
    [DllImport("ncrypt.dll")] static extern int NCryptFreeObject(nint handle);
    [DllImport("tbs.dll")] static extern int Tbsi_GetDeviceInfo(uint size, ref uint info);

    /// <summary>Counts a run whose kept key did not open in <paramref name="path"/>; true at the <see cref="MissRuns"/>th in a row (the count starts again). A run whose key opened clears it. False when the count cannot be kept.</summary>
    internal static bool Missed(string? path, bool opened)
    {
        if (path is null) return false;
        try
        {
            if (opened)
            {
                File.Delete(path);
                return false;
            }
            var runs = (File.Exists(path) && int.TryParse(File.ReadAllText(path), out var n) ? n : 0) + 1;
            if (runs >= MissRuns) File.Delete(path);
            else File.WriteAllText(path, runs.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return runs >= MissRuns;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static DeviceKey? Make(ILogger log, string name, IReadOnlyList<CngProvider> providers, bool overwrite)
    {
        foreach (var provider in providers)
            foreach (var algorithm in provider == Platform ? new[] { CngAlgorithm.ECDsaP256, CngAlgorithm.Rsa } : [CngAlgorithm.ECDsaP256])
            {
                try
                {
                    var made = new CngKeyCreationParameters { Provider = provider, ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing, KeyCreationOptions = overwrite ? CngKeyCreationOptions.OverwriteExistingKey : CngKeyCreationOptions.None };
                    if (algorithm == CngAlgorithm.Rsa) made.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
                    CngKey.Create(algorithm, name, made).Dispose();
                    var key = Opened(name, provider);
                    log.LogInformation("Device key: made ({Kind}, {Algorithm})", key.Kind, algorithm.Algorithm);
                    return key;
                }
                catch (Exception e)  // not made, or not kept (Wine)
                {
                    log.LogInformation("Device key: {Provider} has no {Algorithm} key ({Error})", provider.Provider, algorithm.Algorithm, e.GetType().Name);
                }
            }
        log.LogWarning("Device key: none on this PC, the session stays unbound");
        return null;
    }

    static DeviceKey Opened(string name, CngProvider provider)
    {
        var key = CngKey.Open(name, provider, CngKeyOpenOptions.Silent);
        try
        {
            if (key.AlgorithmGroup != CngAlgorithmGroup.ECDsa && key.AlgorithmGroup != CngAlgorithmGroup.Rsa) throw new CryptographicException("device key: not a signing key");
            return new(key, provider == Platform ? "tpm" : "soft");
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }
}

/// <summary>The device key of the process: opened or made once, in the background (the launcher starts it at its start), and made again at most once a run when it cannot sign (<see cref="DeviceKey.Renew"/>).
/// The task never fails: no key is null.</summary>
public sealed class DeviceKeySource(Func<DeviceKey?> open, Func<DeviceKey, DeviceKey?> renew)
{
    readonly Lock gate = new();
    Task<DeviceKey?>? key;
    bool renewed;

    public Task<DeviceKey?> Get()
    {
        lock (gate) return key ??= Task.Run(() => Safe(open));
    }

    /// <summary>A new key in place of <paramref name="broken"/>; the second call of a run keeps the key it has.</summary>
    public Task<DeviceKey?> Renew(DeviceKey broken)
    {
        lock (gate)
        {
            if (renewed && key is not null) return key;
            renewed = true;
            return key = Task.Run(() => Safe(() => renew(broken)));
        }
    }

    static DeviceKey? Safe(Func<DeviceKey?> make)
    {
        try { return make(); }
        catch (Exception) { return null; }  // DeviceKey.Open and Renew never throw; a test's may
    }
}

/// <summary>The proof of the device key the launcher's session carries (docs/launcher.md#device-key): the cookie <c>hr_bound</c> on <b>every</b> request with the session cookie, so that the server's rule E (a session used with a live proof
/// and without the cookie within 5 minutes) never sees a real launcher on its "without" side. The value is the last proof this process got, live or run out (the server counts one that ran out for neither side), or `pending` before the first.
/// A new one is fetched in the background, never inside a request: when the last is 10 minutes old (the age is the tick count, which goes on while the PC sleeps; the PC's clock is never read), from <c>/auth/device/refresh</c>
/// (a nonce signed with the key; the same signed nonce goes to <c>/auth/device/bind</c> only after a 409 for a session bound to a different key), under its own 30-second limit. A failed fetch keeps the last proof and tries again after 1, 2, 4, 8, then 10 minutes; a key that
/// cannot sign 3 times in a row is made again once. Only a 404 that says `off` (binding off, a session the server does not bind) or a launcher without a key asks again in an hour, a refused key once a day; a 404 without it
/// (a server restarting, one without this route) is a failed fetch like any other.</summary>
/// <param name="keys">The device key (null: none on this PC).</param>
/// <param name="ticks">Milliseconds that go on through sleep (<see cref="Environment.TickCount64"/>; the tests pass theirs).</param>
public sealed class DeviceProof(DeviceKeySource keys, ILogger log, Func<long>? ticks = null)
{
    public const string Cookie = "hr_bound", Pending = "pending";

    /// <summary>A proof is fetched again after this long (the server's lives 15 minutes).</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(10);

    static readonly TimeSpan Wait = TimeSpan.FromSeconds(30), Off = TimeSpan.FromHours(1), Refused = TimeSpan.FromDays(1);
    const int SignTries = 3;

    /// <summary>The proof held for a session (null: none yet), when the next fetch is due and the failed fetches in a row. Replaced whole, under the lock.</summary>
    sealed record Held(string Session, string? Proof, long Next, int Failures);

    readonly Func<long> ticks = ticks ?? (() => Environment.TickCount64);
    readonly Lock gate = new();
    Held? held;
    bool fetching;
    Task fetch = Task.CompletedTask;
    int signFailures;  // only the one running fetch touches it

    /// <summary>The fetch running or last run (the tests wait for it).</summary>
    internal Task Fetched
    {
        get { lock (gate) return fetch; }
    }

    /// <summary>The value of <see cref="Cookie"/> for a request with <paramref name="session"/>, at once; starts a fetch in the background when one is due. <paramref name="send"/> sends the key's own requests past the proof;
    /// <paramref name="like"/> is the request they take the server's address and the launcher's User-Agent from (rule D holds the session to it).</summary>
    internal string For(string session, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, HttpRequestMessage like)
    {
        lock (gate)
        {
            if (held?.Session != session) held = new(session, null, long.MinValue, 0);  // another sign-in: its own proof
            if (!fetching && ticks() >= held.Next)
            {
                fetching = true;
                var (root, agent) = (new Uri(like.RequestUri!, "/"), like.Headers.UserAgent.ToString());
                fetch = Task.Run(() => Refresh(session, root, agent, send));
            }
            return held.Proof ?? Pending;
        }
    }

    async Task Refresh(string session, Uri root, string agent, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        (string? Proof, TimeSpan After)? got = null;
        try
        {
            using var limit = new CancellationTokenSource(Wait);
            got = await Ask(session, root, agent, send, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e)  // the network, a server error, a proxy's challenge, a limit, the key: the last proof goes on
        {
            log.LogInformation("Device key: no new proof ({Error}: {Message}), the last one goes on", e.GetType().Name, e.Message);
        }
        lock (gate)
        {
            if (held?.Session == session)
            {
                var failures = got is null ? held.Failures + 1 : 0;
                var after = got?.After ?? TimeSpan.FromMinutes(Math.Min(10, 1 << Math.Min(failures - 1, 4)));
                held = new(session, got?.Proof ?? held.Proof, ticks() + (long)after.TotalMilliseconds, failures);
            }
            fetching = false;
        }
    }

    /// <summary>A new proof and when to ask again; no proof (null) when there is none to have: binding off, a signed-out session, no key, a refused key. Anything else throws.</summary>
    async Task<(string? Proof, TimeSpan After)> Ask(string session, Uri root, string agent, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        async Task<(HttpStatusCode Status, JsonNode? Body)> Post(string path, Dictionary<string, string> form)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, path)) { Content = new FormUrlEncodedContent(form) };
            request.Headers.TryAddWithoutValidation("Cookie", $"{ServerSessionApi.Cookie}={session}");
            request.Headers.Add("X-Requested-With", "launcher");
            request.Headers.TryAddWithoutValidation("User-Agent", agent);
            using var response = await send(request, ct).ConfigureAwait(false);
            JsonNode? body = null;
            try { body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
            catch (JsonException) { }
            return (response.StatusCode, body);
        }
        var (status, asked) = await Post("/auth/device/refresh", []).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound && (string?)asked?["status"] == "off") return (null, Off);  // binding off, a session that is not the launcher's own. Any other 404 is a failure: a server restarting misses every route
        if (status == HttpStatusCode.Unauthorized) return (null, Every);  // the session ended: the request itself says so
        if (status != HttpStatusCode.OK || (string?)asked?["nonce"] is not { } nonce) throw new HttpRequestException($"the server answered {(int)status}");
        DeviceKey? k;
        try { k = await keys.Get().WaitAsync(ct).ConfigureAwait(false); }  // made at the launcher's start: ready by now but on a slow TPM
        catch (Exception e) when (e is not OperationCanceledException) { k = null; }
        if (k is null) return (null, Off);
        string sig;
        try
        {
            sig = k.Sign("hr-device\n" + nonce);
            signFailures = 0;
        }
        catch (Exception e) when (DeviceKey.Gone(e))  // a busy store is tried again later and never counts
        {
            if (++signFailures >= SignTries)  // the key is gone under its name (a reset TPM). One new key a run; the server takes it once in 30 days
            {
                signFailures = 0;
                log.LogWarning("Device key: signing failed {Tries} times in a row ({Error}), a new key is made", SignTries, e.GetType().Name);
                await keys.Renew(k).WaitAsync(ct).ConfigureAwait(false);  // the next fetch binds it
            }
            throw;
        }
        var form = new Dictionary<string, string> { ["key"] = k.Jwk, ["kind"] = k.Kind, ["nonce"] = nonce, ["sig"] = sig };
        var (got, body) = await Post("/auth/device/refresh", form).ConfigureAwait(false);
        if (got == HttpStatusCode.Conflict && (string?)body?["status"] == "bind")
        {
            (got, body) = await Post("/auth/device/bind", form).ConfigureAwait(false);
            log.LogInformation("Device key: session bound ({Status})", (int)got);
        }
        if (got == HttpStatusCode.OK && (string?)body?["bound"] is { } proof) return (proof, Every);
        if (got == HttpStatusCode.Conflict && (string?)body?["status"] == "refused")
        {
            log.LogWarning("Device key: the server keeps another key for this session, asked again in a day");
            return (null, Refused);
        }
        throw new HttpRequestException($"the server answered {(int)got} {(string?)body?["status"]}");
    }
}

/// <summary>Adds the device key's proof (<see cref="DeviceProof"/>) to every request that carries the session cookie, without waiting for it.</summary>
public sealed class DeviceProofHandler(DeviceProof proof) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var prefix = ServerSessionApi.Cookie + "=";
        if (request.Headers.TryGetValues("Cookie", out var values) && string.Join("; ", values) is var cookies
            && cookies.Split(';').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith(prefix, StringComparison.Ordinal)) is { } session)
        {
            var bound = proof.For(session[prefix.Length..], (m, t) => base.SendAsync(m, t), request);
            request.Headers.Remove("Cookie");
            request.Headers.TryAddWithoutValidation("Cookie", $"{cookies}; {DeviceProof.Cookie}={bound}");
        }
        return base.SendAsync(request, cancel);
    }
}
