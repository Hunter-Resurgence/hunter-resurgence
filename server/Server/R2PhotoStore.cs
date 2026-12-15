// The pictures in a private Cloudflare R2 bucket, over its S3 API (#1843): object `photos/<account id>/<name>`, path-style, signed by <see cref="SigV4"/>.
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace Resurgence.Server;

/// <summary>The settings' `photo_store` block. It is kept in <c>Settings.Cfg</c> as a JSON value that writes only its host and bucket, so a dump of the cfg never holds the keys; ToString never does either.</summary>
[JsonConverter(typeof(R2ConfigRedacted))]
public sealed record R2Config(Uri Endpoint, string Bucket, string AccessKeyId, string SecretAccessKey)
{
    static readonly string[] Keys = ["endpoint", "bucket", "access_key_id", "secret_access_key"];

    public override string ToString() => $"{Endpoint.Host}/{Bucket}";

    /// <summary>Null when the block is absent. InvalidDataException names the key that is wrong, `photo_store.<key>`, and never quotes a value.</summary>
    public static R2Config? Parse(JsonNode? node)
    {
        if (node is null || node is JsonValue empty && empty.TryGetValue<string>(out var text) && text.Length == 0) return null;  // an empty text is unset, as for the other settings (and the staging guard)
        if (node is JsonValue kept && kept.TryGetValue<R2Config>(out var again)) return again;  // read from Settings.Cfg
        if (node is not JsonObject block) throw new InvalidDataException("photo_store: an object with endpoint, bucket, access_key_id and secret_access_key");
        foreach (var (key, _) in block)
            if (!Keys.Contains(key)) throw new InvalidDataException($"photo_store.{key}: unknown key");
        string Text(string key) => Settings.Text(block, key) ?? throw new InvalidDataException($"photo_store.{key}: missing (non-empty text)");
        var endpoint = Text("endpoint");
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.AbsolutePath != "/" || endpoint.AsSpan().IndexOfAny('?', '#') >= 0)
            throw new InvalidDataException("photo_store.endpoint: an https URL with a host only (no credentials, path, query or fragment)");
        var bucket = Text("bucket");
        if (bucket.Length is < 3 or > 63 || !bucket.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.'))
            throw new InvalidDataException("photo_store.bucket: 3 to 63 lower-case letters, digits, - or .");
        return new R2Config(uri, bucket, Text("access_key_id"), Text("secret_access_key"));
    }
}

sealed class R2ConfigRedacted : JsonConverter<R2Config>
{
    public override R2Config Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => throw new NotSupportedException();
    public override void Write(Utf8JsonWriter writer, R2Config value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

/// <summary>R2 answered with an error, or did not answer: the operation, the HTTP status and the S3 error code. Never a key, a name or a signature.</summary>
public sealed class R2Exception(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Size, modification time and ETag come from HeadObject; the ETag of a single PUT is the object's MD5, so `Md5` is set when the ETag is 32 hex digits (a multipart upload's is not).
/// A request is tried up to three times when it times out, fails to connect, or answers 5xx or 429; any 4xx is final.</summary>
public sealed class R2PhotoStore : IPhotoStore
{
    const string Region = "auto", Service = "s3";
    const int Attempts = 3;
    const int DeleteBatch = 1000;
    static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(30) };

    readonly R2Config config;
    readonly HttpClient http;

    public R2PhotoStore(R2Config config, HttpClient? http = null)
    {
        this.config = config;
        this.http = http ?? Shared;
    }

    /// <summary>Tests set the clock and a zero backoff.</summary>
    internal Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;
    internal TimeSpan Backoff { get; init; } = TimeSpan.FromMilliseconds(250);

    internal static string KeyOf(long account, string name) => $"{Prefix(account)}{PhotoStores.CheckName(name)}";

    static string Prefix(long account) => $"photos/{account.ToString(CultureInfo.InvariantCulture)}/";

    string ObjectPath(string key) => $"/{config.Bucket}/{key}";

    static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "application/octet-stream",  // the saved score pages (kills_*.html) are served by the server, never by the bucket: never text/html
    };

    public PhotoInfo? Stat(long account, string name)
    {
        var reply = Call("HeadObject", HttpMethod.Head, ObjectPath(KeyOf(account, name)), []);
        if (reply.Status == 404) return null;
        Expect(reply, "HeadObject");
        return new PhotoInfo(name, reply.Length ?? 0, reply.Modified ?? default, Md5Of(reply.ETag));
    }

    public byte[]? Read(long account, string name)
    {
        var reply = Call("GetObject", HttpMethod.Get, ObjectPath(KeyOf(account, name)), []);
        if (reply.Status == 404 && ErrorCode(reply) != "NoSuchBucket") return null;  // a wrong bucket name is a misconfiguration, not a missing picture
        Expect(reply, "GetObject");
        return reply.Body;
    }

    public bool Write(long account, string name, byte[] bytes, bool overwrite = true)
    {
        var reply = Call("PutObject", HttpMethod.Put, ObjectPath(KeyOf(account, name)), [], bytes, ContentType(name), md5: true, ifNoneMatch: !overwrite);
        // a 412 after a retry may be our own first attempt that did land: the bytes are then the same ones, so "exists" is still true
        if (!overwrite && reply.Status == 412) return false;
        Expect(reply, "PutObject");
        return true;
    }

    /// <summary>R2 answers 204 to a DeleteObject of a missing key, so "it was not there" is read with a HeadObject first.</summary>
    public bool Delete(long account, string name)
    {
        var path = ObjectPath(KeyOf(account, name));
        var head = Call("HeadObject", HttpMethod.Head, path, []);
        if (head.Status == 404) return false;
        Expect(head, "HeadObject");
        Expect(Call("DeleteObject", HttpMethod.Delete, path, []), "DeleteObject");
        return true;
    }

    public IReadOnlyList<PhotoInfo> List(long account, string prefix = "")
    {
        var head = Prefix(account);
        return [.. Objects(head + prefix)
            .Select(o => (Name: o.Key[head.Length..], o.Info))
            .Where(o => PhotoStores.ValidName(o.Name))  // a key under another folder or a temporary name is no picture of the account
            .Select(o => o.Info with { Name = o.Name })
            .OrderBy(p => p.Name, StringComparer.Ordinal)];
    }

    /// <summary>Lists the prefix, then deletes in batches of 1000. A batch that fails, or reports one key it could not delete, throws: the account is not deleted.</summary>
    public int DeleteAccount(long account)
    {
        var keys = Objects(Prefix(account)).Select(o => o.Key).ToList();  // every key under the folder, whatever its name
        foreach (var batch in keys.Chunk(DeleteBatch))
            DeleteKeys(batch);
        return keys.Count;
    }

    /// <summary>One DeleteObjects request for at most 1000 keys; throws when it fails or reports a key it did not delete.</summary>
    internal void DeleteKeys(string[] batch)
    {
        var body = new XDocument(new XElement("Delete", new XElement("Quiet", "false"), batch.Select(k => new XElement("Object", new XElement("Key", k)))));
        var reply = Call("DeleteObjects", HttpMethod.Post, $"/{config.Bucket}", [("delete", "")], Encoding.UTF8.GetBytes(body.ToString(SaveOptions.DisableFormatting)), "application/xml", md5: true);
        Expect(reply, "DeleteObjects");
        var failed = Parse(reply, "DeleteObjects").Root!.Elements().Where(e => e.Name.LocalName == "Error").ToList();  // a 200 can still carry per-key errors
        if (failed.Count > 0)
            throw new R2Exception($"R2 DeleteObjects: {failed.Count} of {batch.Length} not deleted, {Code(failed[0].Elements().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value)}");
    }

    public IEnumerable<long> Accounts()
    {
        var ids = new List<long>();
        string? token = null;
        do
        {
            var page = Parse(Page("photos/", "/", token), "ListObjectsV2").Root!;
            foreach (var folder in page.Elements().Where(e => e.Name.LocalName == "CommonPrefixes").SelectMany(e => e.Elements()).Where(e => e.Name.LocalName == "Prefix"))
                if (folder.Value.Split('/') is ["photos", var id, ""] && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var account))
                    ids.Add(account);
            token = Next(page);
        } while (token is not null);
        return ids;
    }

    IEnumerable<(string Key, PhotoInfo Info)> Objects(string prefix)
    {
        string? token = null;
        do
        {
            var page = Parse(Page(prefix, null, token), "ListObjectsV2").Root!;
            foreach (var item in page.Elements().Where(e => e.Name.LocalName == "Contents"))
            {
                string? Field(string name) => item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
                if (Field("Key") is not { } key || !long.TryParse(Field("Size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                    || !DateTimeOffset.TryParse(Field("LastModified"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var modified))
                    throw new R2Exception("R2 ListObjectsV2: an entry could not be read");
                yield return (key, new PhotoInfo(key, size, modified.UtcDateTime, Md5Of(Field("ETag"))));
            }
            token = Next(page);
        } while (token is not null);
    }

    Reply Page(string prefix, string? delimiter, string? token)
    {
        List<(string, string)> query = [("list-type", "2"), ("prefix", prefix)];
        if (delimiter is not null) query.Add(("delimiter", delimiter));
        if (token is not null) query.Add(("continuation-token", token));
        var reply = Call("ListObjectsV2", HttpMethod.Get, $"/{config.Bucket}", [.. query]);
        Expect(reply, "ListObjectsV2");
        return reply;
    }

    static string? Next(XElement page) =>
        page.Elements().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value == "true"
            ? page.Elements().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value is { Length: > 0 } token ? token : throw new R2Exception("R2 ListObjectsV2: a truncated page without a continuation token")
            : null;

    static XDocument Parse(Reply reply, string operation)
    {
        try { return XDocument.Parse(Encoding.UTF8.GetString(reply.Body)); }
        catch (XmlException) { throw new R2Exception($"R2 {operation}: the answer is not XML"); }
    }

    static string? Md5Of(string? etag) => etag?.Trim('"') is { Length: 32 } hex && hex.All(char.IsAsciiHexDigit) ? hex.ToLowerInvariant() : null;

    /// <summary>The S3 error code of an error answer, as plain letters and digits; anything else is not repeated.</summary>
    static string Code(string? code) => code is { Length: > 0 and <= 64 } && code.All(char.IsAsciiLetterOrDigit) ? code : "";

    static string? ErrorCode(Reply reply)
    {
        try { return Code(XDocument.Parse(Encoding.UTF8.GetString(reply.Body)).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value); }
        catch (XmlException) { return null; }  // a HEAD answer or a proxy's page has no S3 error
    }

    static void Expect(Reply reply, string operation)
    {
        if (reply.Status is >= 200 and < 300) return;
        throw new R2Exception($"R2 {operation}: HTTP {reply.Status} {ErrorCode(reply)}".TrimEnd());
    }

    sealed record Reply(int Status, byte[] Body, string? ETag, long? Length, DateTime? Modified);

    /// <summary>One signed request, tried up to <see cref="Attempts"/> times on a timeout, a connection error, a 5xx or a 429; the last answer is returned either way, a connection error throws.</summary>
    Reply Call(string operation, HttpMethod method, string path, (string Name, string Value)[] query, byte[]? body = null, string? contentType = null, bool md5 = false, bool ifNoneMatch = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var now = Clock();
                var payload = body ?? [];
                var sha = SigV4.Sha256Hex(payload);
                var stamp = SigV4.Stamp(now);
                var url = config.Endpoint.GetLeftPart(UriPartial.Authority) + SigV4.Encode(path, keepSlash: true) + (query.Length > 0 ? "?" + SigV4.Query(query) : "");
                using var request = new HttpRequestMessage(method, url);
                List<(string, string)> signed = [("host", config.Endpoint.Authority), ("x-amz-content-sha256", sha), ("x-amz-date", stamp)];
                if (body is not null)
                {
                    request.Content = new ByteArrayContent(payload) { Headers = { ContentType = MediaTypeHeaderValue.Parse(contentType!) } };
                    signed.Add(("content-type", contentType!));
                    if (md5)
                    {
                        var hash = MD5.HashData(payload);
                        request.Content.Headers.ContentMD5 = hash;
                        signed.Add(("content-md5", Convert.ToBase64String(hash)));
                    }
                }
                if (ifNoneMatch)
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", "*");
                    signed.Add(("if-none-match", "*"));
                }
                request.Headers.TryAddWithoutValidation("x-amz-content-sha256", sha);
                request.Headers.TryAddWithoutValidation("x-amz-date", stamp);
                request.Headers.TryAddWithoutValidation("Authorization", SigV4.Authorization(config.AccessKeyId, config.SecretAccessKey, Region, Service, method.Method, path, query, signed, sha, now));
                using var response = http.Send(request);
                using var stream = response.Content.ReadAsStream();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                var status = (int)response.StatusCode;
                if (attempt < Attempts && (status >= 500 || status == 429))
                {
                    Thread.Sleep(Backoff * attempt);
                    continue;
                }
                return new Reply(status, buffer.ToArray(), response.Headers.ETag?.Tag, response.Content.Headers.ContentLength, response.Content.Headers.LastModified?.UtcDateTime);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or TimeoutException)
            {
                if (attempt == Attempts) throw new R2Exception($"R2 {operation}: no answer ({e.GetType().Name})", e);
                Thread.Sleep(Backoff * attempt);
            }
        }
    }
}
