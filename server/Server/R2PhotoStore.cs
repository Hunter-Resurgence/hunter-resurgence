// The pictures in a private Cloudflare R2 bucket, over its S3 API (#1843): object `photos/<account id>/<name>`, path-style, signed by <see cref="SigV4"/>; the requests are <see cref="R2Client"/>'s.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace Resurgence.Server;

/// <summary>The settings' `photo_store` and `backup_store` blocks. It is kept in <c>Settings.Cfg</c> as a JSON value that writes only its host and bucket, so a dump of the cfg never holds the keys; ToString never does either.</summary>
// For a bucket made in Cloudflare's EU jurisdiction the endpoint is the jurisdiction's own, `https://<account>.eu.r2.cloudflarestorage.com`, for the pictures and for the backups.
[JsonConverter(typeof(R2ConfigRedacted))]
public sealed record R2Config(Uri Endpoint, string Bucket, string AccessKeyId, string SecretAccessKey)
{
    static readonly string[] Keys = ["endpoint", "bucket", "access_key_id", "secret_access_key"];

    public override string ToString() => $"{Endpoint.Host}/{Bucket}";

    /// <summary>Null when the block is absent. InvalidDataException names the key that is wrong, `&lt;section&gt;.&lt;key&gt;`, and never quotes a value. `section` is the settings key of the block (`photo_store` or `backup_store`).</summary>
    public static R2Config? Parse(JsonNode? node, string section = "photo_store")
    {
        if (node is null || node is JsonValue empty && empty.TryGetValue<string>(out var text) && text.Length == 0) return null;  // an empty text is unset, as for the other settings (and the staging guard)
        if (node is JsonValue kept && kept.TryGetValue<R2Config>(out var again)) return again;  // read from Settings.Cfg
        if (node is not JsonObject block) throw new InvalidDataException($"{section}: an object with endpoint, bucket, access_key_id and secret_access_key");
        foreach (var (key, _) in block)
            if (!Keys.Contains(key)) throw new InvalidDataException($"{section}.{key}: unknown key");
        string Text(string key) => Settings.Text(block, key) ?? throw new InvalidDataException($"{section}.{key}: missing (non-empty text)");
        var endpoint = Text("endpoint");
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.AbsolutePath != "/" || endpoint.AsSpan().IndexOfAny('?', '#') >= 0)
            throw new InvalidDataException($"{section}.endpoint: an https URL with a host only (no credentials, path, query or fragment)");
        var bucket = Text("bucket");
        if (bucket.Length is < 3 or > 63 || !bucket.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.'))
            throw new InvalidDataException($"{section}.bucket: 3 to 63 lower-case letters, digits, - or .");
        return new R2Config(uri, bucket, Text("access_key_id"), Text("secret_access_key"));
    }
}

sealed class R2ConfigRedacted : JsonConverter<R2Config>
{
    public override R2Config Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => throw new NotSupportedException();
    public override void Write(Utf8JsonWriter writer, R2Config value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

/// <summary>R2 answered with an error, or did not answer: the operation, the HTTP status and the S3 error code. Never a key, a name or a signature.
/// `Status` is that HTTP status, 0 when there was no usable answer.</summary>
public class R2Exception(string message, Exception? inner = null, int status = 0) : IOException(message, inner)
{
    public int Status => status;

    /// <summary>The store answered, and the time ran out while the body was still arriving (seen only where the body is read apart from the headers, the limited reads).</summary>
    public bool Stalled { get; init; }
}

/// <summary>Size, modification time and ETag come from HeadObject; the ETag of a single PUT is the object's MD5, so `Md5` is set when the ETag is 32 hex digits (a multipart upload's is not).
/// A request is tried up to three times when it times out, fails to connect, or answers 5xx or 429; any 4xx is final.
/// The reads of a request a player waits for (<see cref="PictureReads.PlayerWaits"/>) are limited instead (<see cref="PhotoReadLimits"/>, <see cref="PictureReadGate"/>); writes and deletes, their own lookups included, never are.</summary>
public sealed class R2PhotoStore : IPhotoStore
{
    const int DeleteBatch = 1000;

    readonly R2Client client, limited;
    readonly PictureReadGate gate;

    public R2PhotoStore(R2Config config, HttpClient? http = null, PhotoReadLimits? limits = null, Func<long>? ticks = null, Action<string>? log = null)
    {
        limits ??= PhotoReadLimits.Default;
        client = new R2Client(config, http);
        limited = new R2Client(config, http) { Tries = limits.Tries, TryLimit = limits.Timeout };
        gate = new PictureReadGate(limits, ticks ?? (() => Environment.TickCount64), log ?? Console.WriteLine);
    }

    T Read<T>(Func<R2Client, T> read) => PictureReads.PlayerWaits.Value ? gate.Read(_ => read(limited)) : read(client);

    /// <summary>Tests set the clock and a zero backoff.</summary>
    internal Func<DateTime> Clock { get => client.Clock; init => client.Clock = limited.Clock = value; }
    internal TimeSpan Backoff { get => client.Backoff; init => client.Backoff = limited.Backoff = value; }

    internal static string KeyOf(long account, string name) => $"{Prefix(account)}{PhotoStores.CheckName(name)}";

    static string Prefix(long account) => $"photos/{account.ToString(CultureInfo.InvariantCulture)}/";

    static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "application/octet-stream",  // the saved score pages (kills_*.html) are served by the server, never by the bucket: never text/html
    };

    public PhotoInfo? Stat(long account, string name)
    {
        var key = KeyOf(account, name);  // a refused name throws before a turn is waited for
        return Read(client =>
        {
            var reply = client.Call("HeadObject", HttpMethod.Head, client.ObjectPath(key), []);
            if (client.Missing(reply, "HeadObject", "photos/")) return null;
            client.Expect(reply, "HeadObject");
            if (reply.Length is not { } length || reply.Modified is not { } modified) throw new R2Exception("R2 HeadObject: the answer has no Content-Length or Last-Modified");
            return new PhotoInfo(name, length, modified, R2Client.Md5Of(reply.ETag));
        });
    }

    public byte[]? Read(long account, string name)
    {
        var key = KeyOf(account, name);
        return Read(client =>
        {
            var reply = client.Call("GetObject", HttpMethod.Get, client.ObjectPath(key), []);
            if (client.Missing(reply, "GetObject", "photos/")) return null;
            client.Expect(reply, "GetObject");
            return reply.Body;
        });
    }

    public bool Write(long account, string name, byte[] bytes, bool overwrite = true)
    {
        var reply = client.Call("PutObject", HttpMethod.Put, client.ObjectPath(KeyOf(account, name)), [], bytes, ContentType(name), md5: true, ifNoneMatch: !overwrite);
        // a 412 after a retry may be our own first attempt that did land: the bytes are then the same ones, so "exists" is still true
        if (!overwrite && reply.Status == 412) return false;
        client.Expect(reply, "PutObject");
        return true;
    }

    /// <summary>R2 answers 204 to a DeleteObject of a missing key, so "it was not there" is read with a HeadObject first.</summary>
    public bool Delete(long account, string name)
    {
        var path = client.ObjectPath(KeyOf(account, name));
        var head = client.Call("HeadObject", HttpMethod.Head, path, []);
        if (client.Missing(head, "HeadObject", "photos/")) return false;
        client.Expect(head, "HeadObject");
        client.Expect(client.Call("DeleteObject", HttpMethod.Delete, path, []), "DeleteObject");
        return true;
    }

    public IReadOnlyList<PhotoInfo> List(long account, string prefix = "")
    {
        var head = Prefix(account);
        IReadOnlyList<PhotoInfo> Listed(R2Client from, Action answered) => [.. from.Objects(head + prefix)
            .Select(o => { answered(); return (Name: o.Key[head.Length..], o.Length, o.ModifiedUtc, o.Md5); })  // the first page is the answer a probe waits for, however many follow
            .Where(o => PhotoStores.ValidName(o.Name))  // a key under another folder or a temporary name is no picture of the account
            .Select(o => new PhotoInfo(o.Name, o.Length, o.ModifiedUtc, o.Md5))
            .OrderBy(p => p.Name, StringComparer.Ordinal)];
        return PictureReads.PlayerWaits.Value ? gate.Read(answered => Listed(limited, answered)) : Listed(client, () => { });
    }

    /// <summary>Lists the prefix, then deletes in batches of 1000. A batch that fails, or reports one key it could not delete, throws: the account is not deleted.</summary>
    public int DeleteAccount(long account)
    {
        var keys = client.Objects(Prefix(account)).Select(o => o.Key).ToList();  // every key under the folder, whatever its name
        foreach (var batch in keys.Chunk(DeleteBatch))
            DeleteKeys(batch);
        return keys.Count;
    }

    /// <summary>One DeleteObjects request for at most 1000 keys; throws when it fails or reports a key it did not delete.</summary>
    internal void DeleteKeys(string[] batch)
    {
        var body = new XDocument(new XElement("Delete", new XElement("Quiet", "false"), batch.Select(k => new XElement("Object", new XElement("Key", k)))));
        var reply = client.Call("DeleteObjects", HttpMethod.Post, client.BucketPath, [("delete", "")], Encoding.UTF8.GetBytes(body.ToString(SaveOptions.DisableFormatting)), "application/xml", md5: true);
        client.Expect(reply, "DeleteObjects");
        // a 200 can still carry per-key errors, be an error document, or say nothing: every key sent must be confirmed in a <Deleted>
        var root = R2Client.Parse(reply, "DeleteObjects").Root!;
        if (root.Name.LocalName != "DeleteResult") throw new R2Exception($"R2 DeleteObjects: the answer is not a DeleteResult ({client.Code(root.Name.LocalName)})");
        var failed = root.Elements().Where(e => e.Name.LocalName == "Error").ToList();
        var deleted = root.Elements().Where(e => e.Name.LocalName == "Deleted").Select(e => e.Elements().FirstOrDefault(k => k.Name.LocalName == "Key")?.Value).ToHashSet();
        var unconfirmed = batch.Count(k => !deleted.Contains(k));
        if (failed.Count > 0 || unconfirmed > 0)
            throw new R2Exception($"R2 DeleteObjects: {Math.Max(failed.Count, unconfirmed)} of {batch.Length} not deleted, {client.Code(failed.FirstOrDefault()?.Elements().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value)}".TrimEnd(',', ' '));
    }

    public IEnumerable<long> CardFolders()
    {
        var ids = new List<long>();
        foreach (var page in client.Pages("photos/-", "/"))
            foreach (var folder in page.Elements().Where(e => e.Name.LocalName == "CommonPrefixes").SelectMany(e => e.Elements()).Where(e => e.Name.LocalName == "Prefix"))
                if (folder.Value.Split('/') is ["photos", var id, ""] && id.StartsWith('-') && long.TryParse(id[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var account) && account > 0)
                    ids.Add(account);
        return ids;
    }

    public IEnumerable<long> Accounts()
    {
        var ids = new List<long>();
        foreach (var page in client.Pages("photos/", "/"))
            foreach (var folder in page.Elements().Where(e => e.Name.LocalName == "CommonPrefixes").SelectMany(e => e.Elements()).Where(e => e.Name.LocalName == "Prefix"))
                if (folder.Value.Split('/') is ["photos", var id, ""] && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var account))
                    ids.Add(account);
        return ids;
    }
}
