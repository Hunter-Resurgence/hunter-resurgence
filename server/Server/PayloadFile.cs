// The payload a launch may name (docs/hr-core.md#what-a-server-implements): settings.json `launch_payload` `{"file", "version"}`. The file is the signed blob the server only hands out, never reads into;
// it holds no secret, so a staging settings file may hold it too.
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>`file` is an absolute path, `version` a whole number of 0 to 4294967295 (the blob's own version field is a u32).</summary>
public sealed record PayloadFile(string FileName, long Version)
{
    /// <summary>`launch_payload` of the settings, a relative file name taken from <paramref name="baseDir"/>; absent: null. Read at the start and again by <see cref="GmBonusWatch"/>; InvalidDataException says what is wrong.</summary>
    public static PayloadFile? Parse(JsonObject root, string baseDir) => root["launch_payload"] switch
    {
        null => null,
        JsonObject o when o.Count == 2 && o["file"] is JsonValue f && f.TryGetValue<string>(out var file) && file.Length > 0
                          && o["version"] is JsonValue v && v.TryGetValue<long>(out var version) && version is >= 0 and <= uint.MaxValue => new(Path.GetFullPath(file, baseDir), version),
        _ => throw new InvalidDataException("launch_payload: {\"file\": <path>, \"version\": <whole number from 0 to 4294967295>}"),
    };

    public JsonObject ToJson() => new() { ["file"] = FileName, ["version"] = Version };

    /// <summary>The setting back from its <see cref="ToJson"/> (what <see cref="Settings"/> keeps in its Cfg), or null.</summary>
    public static PayloadFile? Of(JsonNode? node) => node is JsonObject o ? new((string)o["file"]!, (long)o["version"]!) : null;

    /// <summary>The file's bytes and their SHA-256 (lowercase hex), read now (a launch and a fetch each look, so replacing the file needs no restart); null when it does not read.</summary>
    public (byte[] Bytes, string Sha256)? Read()
    {
        try
        {
            var bytes = System.IO.File.ReadAllBytes(FileName);
            return (bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
