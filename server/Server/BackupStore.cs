// The database backups in their own private R2 bucket (#1867, #1869): object `backups/<name>-<yyyymmdd>-<HHmmss>.db`, one PUT each, streamed from the file; the requests are <see cref="R2Client"/>'s.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Resurgence.Server;

/// <summary>One object of the backup bucket. `Md5` is lower-case hex when the ETag is 32 hex digits (a single PUT's); null for a multipart upload's.</summary>
public sealed record BackupObject(string Key, long Length, DateTime ModifiedUtc, string? Md5);

/// <summary>What the backup job and the restore commands use. Every method refuses a bad key with ArgumentException and sends no request (<see cref="BackupStores.CheckKey"/>); a failed or refused request is an <see cref="R2Exception"/>
/// that never holds a key, the secret or a signature.</summary>
public interface IBackupStore
{
    /// <summary>Null when there is no such key.</summary>
    BackupObject? Stat(string key);

    /// <summary>Streams the file to the key and keeps nothing of it in memory. False: the key exists already (`If-None-Match: *`, or a bucket lock rule that holds it), nothing changed; throws R2Exception for any other refusal, a file over <see cref="BackupStores.MaxSinglePut"/> (no request)
    /// and an MD5 that is not the file's (the bucket refuses the body).</summary>
    bool Put(string key, string file, string md5Hex);

    /// <summary>Every object under the prefix, across all pages, in key order.</summary>
    IReadOnlyList<BackupObject> List(string prefix = "backups/");

    /// <summary>Streams the object to a new file (IOException when it exists; a file that was not completed is removed). The caller verifies the bytes; R2Exception when there is no such key.</summary>
    void Get(string key, string toFile);

    /// <summary>True: the bucket accepted the delete. False: it refused (a 4xx other than 404: the bucket lock). Used by `admin backups-check` only; nothing else may call it.</summary>
    bool Delete(string key);
}

public static class BackupStores
{
    /// <summary>The most one PUT carries on R2 (5 GiB); multipart upload is not built. A field so a test can lower it.</summary>
    internal static long MaxSinglePut = 5L << 30;

    /// <summary>A file of this size or more gets an alert before it no longer fits (4 GiB). A field so a test can lower it.
    /// Build multipart then: a copy over the limit is never uploaded or pruned, so the disk fills and the bucket's newest copy ages out.</summary>
    internal static long WarnSize = 4L << 30;

    const string Root = "backups/";

    /// <summary>32 hex digits, either case.</summary>
    public static string CheckMd5(string md5Hex) =>
        md5Hex.Length == 32 && md5Hex.All(char.IsAsciiHexDigit) ? md5Hex : throw new ArgumentException("not an MD5: 32 hex digits", nameof(md5Hex));

    /// <summary>A key starts with `backups/`, is longer than that, has at most 200 characters and holds no `..`, `\` or `:` (a prefix may be just `backups/`).</summary>
    public static string CheckKey(string key, bool prefix = false)
    {
        if (!key.StartsWith(Root, StringComparison.Ordinal) || !prefix && key.Length == Root.Length || key.Length > 200 || key.Contains("..", StringComparison.Ordinal) || key.AsSpan().IndexOfAny('\\', ':') >= 0)
            throw new ArgumentException("not a backup key: backups/<name>, at most 200 characters, without .. \\ or :", nameof(key));
        return key;
    }
}

/// <summary>The `backup_store` block of settings.json: the four keys of `photo_store` (same rules, messages say `backup_store.&lt;key&gt;`) and `keep_local`, the newest daily copies that stay on the disk (1 to 30, default 2).
/// It is kept in <c>Settings.Cfg</c> as a value that writes only host and bucket, as `photo_store` is.</summary>
[JsonConverter(typeof(BackupStoreConfigRedacted))]
public sealed record BackupStoreConfig(R2Config Store, int KeepLocal)
{
    public const int KeepLocalDefault = 2, KeepLocalMax = 30;

    public override string ToString() => Store.ToString();

    /// <summary>Null when the block is absent or an empty text. InvalidDataException names the key that is wrong, `backup_store.&lt;key&gt;`, and never quotes a value.</summary>
    public static BackupStoreConfig? Parse(JsonNode? node)
    {
        if (node is null || node is JsonValue empty && empty.TryGetValue<string>(out var text) && text.Length == 0) return null;
        if (node is JsonValue kept && kept.TryGetValue<BackupStoreConfig>(out var again)) return again;  // read from Settings.Cfg
        if (node is not JsonObject block) throw new InvalidDataException("backup_store: an object with endpoint, bucket, access_key_id and secret_access_key (and keep_local)");
        var keep = !block.ContainsKey("keep_local") ? KeepLocalDefault  // absent is the default; a null is a wrong value
            : block["keep_local"] is JsonValue n && n.TryGetValue<int>(out var v) && v is >= 1 and <= KeepLocalMax ? v
            : throw new InvalidDataException($"backup_store.keep_local: a whole number, 1 to {KeepLocalMax}");
        var rest = new JsonObject();
        foreach (var (key, value) in block)
            if (key != "keep_local") rest[key] = value?.DeepClone();
        return new BackupStoreConfig(R2Config.Parse(rest, "backup_store")!, keep);
    }
}

sealed class BackupStoreConfigRedacted : JsonConverter<BackupStoreConfig>
{
    public override BackupStoreConfig Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => throw new NotSupportedException();
    public override void Write(Utf8JsonWriter writer, BackupStoreConfig value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

/// <summary>The backup bucket over <see cref="R2Client"/>. A PUT is tried up to three times (timeout, no connection, 5xx, 429) and a 412 (or the lock's 409) after a retry may be our own first try that did land, so the caller (the upload) checks the key with Stat afterwards.</summary>
public sealed class R2BackupStore : IBackupStore
{
    readonly R2Client client;

    /// <summary>ArgumentException for an endpoint that is not https: the body is sent unsigned and the authorization header goes with it, so the transport must be encrypted (the settings parser refuses one too; a record built by hand did not).</summary>
    public R2BackupStore(R2Config config, HttpClient? http = null)
    {
        if (config.Endpoint.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("the backup store needs an https endpoint", nameof(config));
        client = new R2Client(config, http, knownCodesOnly: true);
    }

    /// <summary>Tests set the clock and a zero backoff.</summary>
    internal Func<DateTime> Clock { get => client.Clock; init => client.Clock = value; }
    internal TimeSpan Backoff { get => client.Backoff; init => client.Backoff = value; }
    internal TimeSpan BodyLimit { get => client.BodyLimit; init => client.BodyLimit = value; }

    public BackupObject? Stat(string key)
    {
        var reply = client.Call("HeadObject", HttpMethod.Head, client.ObjectPath(BackupStores.CheckKey(key)), []);
        if (client.Missing(reply, "HeadObject", "backups/")) return null;
        client.Expect(reply, "HeadObject");
        if (reply.Length is not { } length || reply.Modified is not { } modified) throw new R2Exception("R2 HeadObject: the answer has no Content-Length or Last-Modified");
        return new BackupObject(key, length, modified, R2Client.Md5Of(reply.ETag));
    }

    public bool Put(string key, string file, string md5Hex)
    {
        var path = client.ObjectPath(BackupStores.CheckKey(key));
        BackupStores.CheckMd5(md5Hex);
        var size = new FileInfo(file).Length;
        if (size > BackupStores.MaxSinglePut) throw new R2Exception($"R2 PutObject: {size} bytes is over the single-PUT limit ({BackupStores.MaxSinglePut} bytes)");
        var reply = client.PutFile("PutObject", path, file, md5Hex, "application/octet-stream", ifNoneMatch: true);
        // R2 checks a bucket lock rule before If-None-Match: a locked key that exists answers 409 ObjectLockedByBucketPolicy, not 412 (a lock never refuses a new key)
        if (reply.Status == 412 || reply.Status == 409 && client.ErrorCode(reply) == "ObjectLockedByBucketPolicy") return false;
        client.Expect(reply, "PutObject");
        return true;
    }

    public IReadOnlyList<BackupObject> List(string prefix = "backups/") =>
        [.. client.Objects(BackupStores.CheckKey(prefix, prefix: true)).Select(o => new BackupObject(o.Key, o.Length, o.ModifiedUtc, o.Md5))];

    public void Get(string key, string toFile) =>
        client.Expect(client.GetFile("GetObject", client.ObjectPath(BackupStores.CheckKey(key)), toFile), "GetObject");

    /// <summary>R2 answers 204 to a DELETE of a missing key; a 404 is no delete (a wrong bucket) and throws, as do a 5xx and a 429 that outlasted the tries.</summary>
    public bool Delete(string key)
    {
        var reply = client.Call("DeleteObject", HttpMethod.Delete, client.ObjectPath(BackupStores.CheckKey(key)), []);
        if (reply.Status is >= 400 and < 500 and not 404 and not 429) return false;
        client.Expect(reply, "DeleteObject");
        return true;
    }
}
