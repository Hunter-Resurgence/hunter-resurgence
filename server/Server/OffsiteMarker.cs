// The note beside a local daily copy that the backup bucket holds it (#1867, #1871): `<copy>.offsite`, written after a checked upload and trusted only with a fresh look at the bucket.
using System.Text.Json;

namespace Resurgence.Server;

/// <summary>The file `&lt;copy&gt;.offsite` (JSON: `key`, `length`, `md5`, `mtime_utc`, `uploaded_utc`). Its name matches neither DbBackup's `.part` clean-up, nor the `&lt;name&gt;-&lt;8 digits&gt;.db` rotation, nor staging-reset.sh's `state-[0-9]{8}\.db`.</summary>
public sealed record OffsiteMarker(string Key, long Length, string Md5, DateTime MtimeUtc, DateTime UploadedUtc)
{
    public const string Suffix = ".offsite";

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>Written to a temp name and renamed, so a marker is whole or absent; a write that fails removes its temp file.</summary>
    public void Write(string copy)
    {
        var temp = copy + Suffix + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, copy + Suffix, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    /// <summary>Null when there is none or it cannot be read as a marker.</summary>
    public static OffsiteMarker? Read(string copy)
    {
        try
        {
            if (JsonSerializer.Deserialize<OffsiteMarker>(File.ReadAllText(copy + Suffix), Json) is not { Key: not null, Md5: not null } m) return null;
            BackupStores.CheckKey(m.Key);  // a key Stat would refuse
            return m;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    /// <summary>The bucket holds this copy: its marker is readable, the marker's length and last write time are the copy's (a copy replaced the same day has another), and a fresh Stat of the key answers that length and the marker's MD5.
    /// A Stat that throws is not verified. The file is looked at after the Stat, so a prune deletes it right after the look (#1872).</summary>
    public static bool Verified(IBackupStore store, string copy)
    {
        if (Read(copy) is not { } m) return false;
        try
        {
            if (store.Stat(m.Key) is not { } o || o.Length != m.Length || o.Md5 != m.Md5) return false;
        }
        catch (R2Exception) { return false; }
        var file = new FileInfo(copy);
        return file.Exists && file.Length == m.Length && file.LastWriteTimeUtc == m.MtimeUtc;
    }
}
