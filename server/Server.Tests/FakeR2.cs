using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Resurgence.Server.Tests;

/// <summary>A bucket in a dictionary behind an <see cref="HttpMessageHandler"/>: PutObject (with `If-None-Match: *`), GetObject, HeadObject, DeleteObject (204 even for a missing key, as R2 answers),
/// ListObjectsV2 (prefix, delimiter, continuation-token, pages of <see cref="PageSize"/>) and DeleteObjects. Every request's signature is checked: the fake recomputes it with <see cref="SigV4"/> from what it
/// received (the headers named in SignedHeaders, the path, the query, the body's SHA-256 and MD5), so a header that is sent but not signed, or signed with another value, answers 403.</summary>
sealed class FakeR2 : HttpMessageHandler
{
    public const string Host = "acct.eu.r2.test", Bucket = "bkt", AccessKey = "AKIAFAKEKEY", Secret = "fake-secret-3f9a1c";

    public static R2Config Config { get; } = R2Config.Parse(new JsonObject
    {
        ["endpoint"] = $"https://{Host}", ["bucket"] = Bucket, ["access_key_id"] = AccessKey, ["secret_access_key"] = Secret,
    })!;

    public sealed record Obj(byte[] Bytes, DateTime Modified, string ETag, string? ContentType);

    readonly SortedDictionary<string, Obj> objects = new(StringComparer.Ordinal);

    public int PageSize { get; set; } = 1000;

    /// <summary>A bucket lock rule over every key: a PUT or DELETE of an existing object answers 409 ObjectLockedByBucketPolicy, checked before If-None-Match as R2 does; a new key is still written.</summary>
    public bool Locked { get; set; }

    /// <summary>"METHOD key-or-query" of every request, in order (the key as stored, decoded).</summary>
    public List<string> Requests { get; } = [];

    /// <summary>The headers (lower-case names) of every request, as the fake received them.</summary>
    public List<Dictionary<string, string>> Sent { get; } = [];

    /// <summary>Asked first with `"METHOD target"` (target: the key, or `?` and the query for the bucket); a non-null answer is sent instead of the bucket's.</summary>
    public Func<string, HttpResponseMessage?>? Fault { get; set; }

    public IReadOnlyDictionary<string, Obj> Objects { get { lock (objects) return new Dictionary<string, Obj>(objects); } }

    public static R2PhotoStore Store(FakeR2 fake) => new(Config, new HttpClient(fake)) { Backoff = TimeSpan.Zero };

    public static R2BackupStore BackupStore(FakeR2 fake) => new(Config, new HttpClient(fake)) { Backoff = TimeSpan.Zero };

    /// <summary>An object put there without a request (a bucket that already held it); `etag` defaults to the MD5 of the bytes.</summary>
    public void Seed(string key, byte[] bytes, string? etag = null)
    {
        lock (objects) objects[key] = new Obj(bytes, DateTime.UtcNow, etag ?? Convert.ToHexStringLower(MD5.HashData(bytes)), null);
    }

    public static HttpResponseMessage Error(HttpStatusCode status, string code) =>
        new(status) { Content = new StringContent($"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>{code}</Code><Message>fake</Message></Error>", Encoding.UTF8, "application/xml") };

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => Handle(request);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(Handle(request));

    static string? Header(HttpRequestMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) || r.Content is not null && r.Content.Headers.TryGetValues(name, out v) ? string.Join(",", v) : null;

    HttpResponseMessage Handle(HttpRequestMessage r)
    {
        var body = r.Content is null ? [] : r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        var path = Uri.UnescapeDataString(r.RequestUri!.AbsolutePath);
        var query = r.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Select(p => (Name: Uri.UnescapeDataString(p[0]), Value: Uri.UnescapeDataString(p[1]))).ToList();
        var key = path.StartsWith($"/{Bucket}/", StringComparison.Ordinal) ? path[(Bucket.Length + 2)..] : null;
        var target = key ?? (path == $"/{Bucket}" ? "?" + r.RequestUri.Query.TrimStart('?') : path);
        lock (objects)
        {
            Sent.Add(r.Headers.Concat(r.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>()).ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value)));
            Requests.Add($"{r.Method} {target}");
            if (Signature(r, path, query, body) is { } refused) return refused;
            if (Fault?.Invoke($"{r.Method} {target}") is { } fault) return fault;
            if (key is not null) return Objectwise(r, key, body);
            if (path != $"/{Bucket}") return Error(HttpStatusCode.NotFound, "NoSuchBucket");
            if (r.Method == HttpMethod.Get) return List(query);
            if (r.Method == HttpMethod.Post && query.Any(q => q.Name == "delete")) return DeleteMany(body);
            return Error(HttpStatusCode.NotImplemented, "NotImplemented");
        }
    }

    HttpResponseMessage? Signature(HttpRequestMessage r, string path, List<(string Name, string Value)> query, byte[] body)
    {
        var header = Header(r, "Authorization") ?? "";
        var parts = header.Split(", ");
        if (parts.Length != 3 || !parts[1].StartsWith("SignedHeaders=", StringComparison.Ordinal))
            return Error(HttpStatusCode.Forbidden, "InvalidArgument");
        var names = parts[1]["SignedHeaders=".Length..].Split(';');
        // a header that matters must be signed, and the body's hashes must be the ones sent
        foreach (var must in new[] { "host", "x-amz-date", "x-amz-content-sha256" }.Concat(new[] { "content-md5", "content-type", "if-none-match" }.Where(n => Header(r, n) is not null)))
            if (!names.Contains(must)) return Error(HttpStatusCode.Forbidden, "SignatureDoesNotMatch");
        var sha = Header(r, "x-amz-content-sha256");
        var unsigned = sha == "UNSIGNED-PAYLOAD" && r.Method == HttpMethod.Put && path.StartsWith($"/{Bucket}/backups/", StringComparison.Ordinal);  // only the streamed PUT of a backup (https) is unsigned: the pictures still prove their body hash
        if (!unsigned && sha != SigV4.Sha256Hex(body)) return Error(HttpStatusCode.BadRequest, "XAmzContentSHA256Mismatch");
        if (Header(r, "Content-MD5") is { } md5 && md5 != Convert.ToBase64String(MD5.HashData(body))) return Error(HttpStatusCode.BadRequest, "BadDigest");
        var at = DateTime.ParseExact(Header(r, "x-amz-date")!, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        if (Math.Abs((DateTime.UtcNow - at).TotalMinutes) > 15) return Error(HttpStatusCode.Forbidden, "RequestTimeTooSkewed");
        var signed = names.Select(n => (Name: n, Value: n == "host" ? r.RequestUri!.Authority : Header(r, n) ?? ""));
        var expected = SigV4.Authorization(AccessKey, Secret, "auto", "s3", r.Method.Method, path, query, signed, sha!, at);
        return header == expected ? null : Error(HttpStatusCode.Forbidden, "SignatureDoesNotMatch");
    }

    HttpResponseMessage Objectwise(HttpRequestMessage r, string key, byte[] body)
    {
        var found = objects.GetValueOrDefault(key);
        if (r.Method == HttpMethod.Put)
        {
            if (Locked && found is not null) return Error(HttpStatusCode.Conflict, "ObjectLockedByBucketPolicy");
            if (Header(r, "If-None-Match") == "*" && found is not null) return Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
            var etag = Convert.ToHexStringLower(MD5.HashData(body));
            objects[key] = new Obj(body, DateTime.UtcNow, etag, Header(r, "Content-Type"));
            return new HttpResponseMessage(HttpStatusCode.OK) { Headers = { ETag = new EntityTagHeaderValue($"\"{etag}\"") } };
        }
        if (r.Method == HttpMethod.Delete)
        {
            if (Locked && found is not null) return Error(HttpStatusCode.Conflict, "ObjectLockedByBucketPolicy");
            objects.Remove(key);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (found is null) return r.Method == HttpMethod.Head ? new HttpResponseMessage(HttpStatusCode.NotFound) : Error(HttpStatusCode.NotFound, "NoSuchKey");
        var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(r.Method == HttpMethod.Head ? [] : found.Bytes), Headers = { ETag = new EntityTagHeaderValue($"\"{found.ETag}\"") } };
        reply.Content.Headers.ContentLength = found.Bytes.Length;
        reply.Content.Headers.LastModified = new DateTimeOffset(found.Modified, TimeSpan.Zero);
        return reply;
    }

    HttpResponseMessage List(List<(string Name, string Value)> query)
    {
        string? Arg(string name) => query.FirstOrDefault(q => q.Name == name).Value;
        if (Arg("list-type") != "2") return Error(HttpStatusCode.BadRequest, "InvalidArgument");
        var prefix = Arg("prefix") ?? "";
        var delimiter = Arg("delimiter");
        var entries = new SortedDictionary<string, Obj?>(StringComparer.Ordinal);  // an object, or null for a common prefix
        foreach (var (key, obj) in objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)))
            if (delimiter is not null && key.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal) is var at and >= 0)
                entries[key[..(at + delimiter.Length)]] = null;
            else
                entries[key] = obj;
        var after = Arg("continuation-token");
        var page = entries.Where(e => after is null || string.CompareOrdinal(e.Key, after) > 0).Take(PageSize + 1).ToList();
        var truncated = page.Count > PageSize;
        page = [.. page.Take(PageSize)];
        XNamespace ns = "http://s3.amazonaws.com/doc/2006-03-01/";
        var result = new XElement(ns + "ListBucketResult", new XElement(ns + "Name", Bucket), new XElement(ns + "IsTruncated", truncated ? "true" : "false"));
        if (truncated) result.Add(new XElement(ns + "NextContinuationToken", page[^1].Key));
        foreach (var (key, obj) in page)
            result.Add(obj is null ? new XElement(ns + "CommonPrefixes", new XElement(ns + "Prefix", key))
                : new XElement(ns + "Contents", new XElement(ns + "Key", key), new XElement(ns + "LastModified", obj.Modified.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)),
                    new XElement(ns + "ETag", $"\"{obj.ETag}\""), new XElement(ns + "Size", obj.Bytes.Length)));
        return Xml(result);
    }

    HttpResponseMessage DeleteMany(byte[] body)
    {
        var keys = XDocument.Parse(Encoding.UTF8.GetString(body)).Root!.Elements().Where(e => e.Name.LocalName == "Object").Select(e => e.Elements().Single(k => k.Name.LocalName == "Key").Value).ToList();
        if (keys.Count > 1000) return Error(HttpStatusCode.BadRequest, "MalformedXML");
        foreach (var k in keys) objects.Remove(k);
        return Xml(new XElement("DeleteResult", keys.Select(k => new XElement("Deleted", new XElement("Key", k)))));
    }

    static HttpResponseMessage Xml(XElement root) => new(HttpStatusCode.OK) { Content = new StringContent(new XDocument(root).ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "application/xml") };
}
