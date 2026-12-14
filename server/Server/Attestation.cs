// The attestation of hunts (docs/server.md#attested-hunts): each launch gets a seed, the payload tags every heartbeat with it, and a hunt whose
// heartbeats do not all carry a valid tag of one launch is unattested. Under `enforce` an unattested or flagged hunt is left off the public boards for other players.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public enum AttestationMode { Off, Report, Enforce }

/// <summary>settings.json `attestation` and `payloads`: the mode, the payload the launches are served and the build secret of every payload build whose launches may still run.</summary>
public sealed class Attestation
{
    /// <summary>The heartbeat's header that carries the tag.</summary>
    public const string Header = "X-Hun-T";

    /// <summary>The verdict bits that flag a hunt; the high 16 are counts, recorded only.</summary>
    public const uint FlagBits = 0xFFFF;

    const int SeedBytes = 16, SecretBytes = 32, MacBytes = 16, TagBytes = 4 + 4 + MacBytes;

    public AttestationMode Mode { get; }

    /// <summary>The served payload: its version, its bytes and their SHA-256 (lowercase hex).</summary>
    public int Version { get; }
    public byte[] Blob { get; }
    public string Sha256 { get; }

    readonly Dictionary<int, byte[]> secrets;

    /// <param name="secrets">The build secret (32 bytes) of each payload version; <paramref name="version"/> must have one.</param>
    public Attestation(AttestationMode mode, int version, byte[] blob, IReadOnlyDictionary<int, byte[]> secrets)
    {
        if (mode == AttestationMode.Off) throw new ArgumentException("an attestation is report or enforce", nameof(mode));
        if (!secrets.ContainsKey(version)) throw new ArgumentException("the served payload has no build secret", nameof(secrets));
        (Mode, Version, Blob, Sha256) = (mode, version, blob, Convert.ToHexStringLower(SHA256.HashData(blob)));
        this.secrets = new(secrets);
    }

    public static string Name(AttestationMode mode) => mode switch { AttestationMode.Report => "report", AttestationMode.Enforce => "enforce", _ => "off" };

    public static AttestationMode ModeOf(string? name) => name switch { "report" => AttestationMode.Report, "enforce" => AttestationMode.Enforce, _ => AttestationMode.Off };

    /// <summary>The build secret of a payload version, null for one the settings do not name.</summary>
    public byte[]? SecretOf(long version) => version is >= int.MinValue and <= int.MaxValue && secrets.TryGetValue((int)version, out var s) ? s : null;

    /// <summary>`attestation` (`off`, `report` or `enforce`; absent: off) and `payloads` (`[{version, file, secret}]`: `version` a whole number from 1, unique; `secret` 64 hex digits; exactly one entry names a `file`, the payload served, relative to the
    /// settings file), as cfg keeps them: `{mode, payloads: [{version, file, secret}]}` with the file's full path, or null when off. A mode other than off needs the served payload; InvalidDataException says what is wrong, never with a secret in it.</summary>
    public static JsonObject? Parse(JsonObject root, string baseDir)
    {
        var mode = root["attestation"] switch
        {
            null => AttestationMode.Off,
            JsonValue v when v.TryGetValue<string>(out var s) && s is "off" or "report" or "enforce" => ModeOf(s),
            _ => throw new InvalidDataException("attestation: off, report or enforce"),
        };
        var payloads = new JsonArray();
        var versions = new HashSet<long>();
        var served = 0;
        var list = root["payloads"] is null ? [] : root["payloads"] as JsonArray ?? throw new InvalidDataException("payloads: a list of {version, file, secret}");
        foreach (var entry in list)
        {
            if (entry is not JsonObject e || e["version"] is not JsonValue ver || !ver.TryGetValue<long>(out var version) || version is < 1 or > int.MaxValue || !versions.Add(version))
                throw new InvalidDataException("payloads: each entry has a `version`, a whole number from 1, unique");
            if (e["secret"] is not JsonValue sec || !sec.TryGetValue<string>(out var secret) || secret.Length != SecretBytes * 2 || !secret.All(Uri.IsHexDigit))
                throw new InvalidDataException($"payloads: the `secret` of version {version} is not {SecretBytes * 2} hex digits");
            string? file = null;
            if (e["file"] is { } f)
            {
                if (f is not JsonValue fv || !fv.TryGetValue<string>(out var name) || name.Length == 0)
                    throw new InvalidDataException($"payloads: the `file` of version {version} is not a path");
                file = Path.GetFullPath(name, baseDir);
                if (!File.Exists(file)) throw new InvalidDataException($"payloads: the `file` of version {version} does not exist: {file}");
                served++;
            }
            payloads.Add(new JsonObject { ["version"] = version, ["file"] = file, ["secret"] = secret.ToLowerInvariant() });
        }
        if (served > 1) throw new InvalidDataException("payloads: only one entry names a `file`, the payload the server serves");
        if (mode == AttestationMode.Off) return null;
        if (served == 0) throw new InvalidDataException($"attestation: {Name(mode)} needs the payload the server serves and its build secret (an entry of `payloads` with a `file`)");
        return new JsonObject { ["mode"] = Name(mode), ["payloads"] = payloads };
    }

    /// <summary>The attestation cfg's `attestation` holds (<see cref="Parse"/>), reading the served payload's file; null when off.</summary>
    public static Attestation? Of(JsonNode? setting)
    {
        if (setting is not JsonObject s) return null;
        var entries = s["payloads"]!.AsArray().OfType<JsonObject>().ToList();
        var served = entries.Single(e => e["file"] is not null);
        return new(ModeOf((string?)s["mode"]), (int)(long)served["version"]!, File.ReadAllBytes((string)served["file"]!),
                   entries.ToDictionary(e => (int)(long)e["version"]!, e => Convert.FromHexString((string)e["secret"]!)));
    }

    /// <summary>A fresh seed for one launch.</summary>
    public static byte[] NewSeed() => RandomNumberGenerator.GetBytes(SeedBytes);

    /// <summary>The tag of a heartbeat, `hex(number ‖ verdict ⊕ mask ‖ mac)` (24 bytes, 48 hex digits; numbers little-endian), checked against the launch: `key = HMAC-SHA256(secret, seed)`,
    /// `mask = HMAC-SHA256(key, 0x01 ‖ number)[0..4]`, `mac = HMAC-SHA256(key, 0x02 ‖ len(launch) ‖ launch ‖ number ‖ SHA-256(body) ‖ verdict)[0..16]` with the launch id in ASCII after its length byte.
    /// Its number and verdict, or null when it is malformed or its mac is not this launch's and body's.</summary>
    public static (uint Number, uint Verdict)? Read(byte[] secret, byte[] seed, string launch, ReadOnlySpan<byte> body, string header)
    {
        if (header.Length != TagBytes * 2 || !header.All(Uri.IsHexDigit) || launch.Length is 0 or > 255 || !Ascii.IsValid(launch)) return null;
        var tag = Convert.FromHexString(header);
        var key = HMACSHA256.HashData(secret, seed);
        var number = BinaryPrimitives.ReadUInt32LittleEndian(tag);
        Span<byte> maskInput = stackalloc byte[5];
        maskInput[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(maskInput[1..], number);
        var verdict = BinaryPrimitives.ReadUInt32LittleEndian(tag.AsSpan(4)) ^ BinaryPrimitives.ReadUInt32LittleEndian(HMACSHA256.HashData(key, maskInput));
        var input = new byte[2 + launch.Length + 4 + 32 + 4];
        input[0] = 2;
        input[1] = (byte)launch.Length;
        Encoding.ASCII.GetBytes(launch, input.AsSpan(2));
        var at = 2 + launch.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(at), number);
        SHA256.HashData(body, input.AsSpan(at + 4));
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(at + 36), verdict);
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, input).AsSpan(0, MacBytes), tag.AsSpan(8)) ? (number, verdict) : null;
    }
}

public sealed partial class State
{
    /// <summary>settings.json `attestation` (null: off).</summary>
    public Attestation? Attestation { get; }

    /// <summary>A hunt left off the public boards for other players (<paramref name="e"/> is the alias of its `expeditions` row): judged under enforce, and unattested or flagged.</summary>
    internal static string Shadowed(string e) => $"{e}.attestation = 'enforce' AND ({e}.attested = 0 OR {e}.verdict_flags <> 0)";

    /// <summary>The kills of the account of <paramref name="con"/> made in a hunt that is <see cref="Shadowed"/>; none while the server does not enforce (<see cref="Db.Shadow"/>).</summary>
    internal static HashSet<long> ShadowKills(Db con) => !con.Shadow ? [] :
        [.. con.Rows($"SELECT h.kill_id FROM expeditions e JOIN harvests h ON h.account_id = $a AND json_extract(h.body, '$.expedition_id') = e.id WHERE e.account_id = $a AND {Shadowed("e")}").Select(r => (long)r[0])];

    /// <summary>Whether the harvest <paramref name="kill"/> of the account of <paramref name="con"/> was made in a hunt that is <see cref="Shadowed"/>; false while the server does not enforce.</summary>
    internal static bool IsShadowKill(Db con, long kill) => con.Shadow &&
        con.Scalar($"SELECT 1 FROM harvests h JOIN expeditions e ON e.account_id = $a AND e.id = json_extract(h.body, '$.expedition_id') WHERE h.account_id = $a AND h.kill_id = ? AND {Shadowed("e")}", kill) is not null;

    /// <summary>POST /auth/launch opened the account's latest hunt for <paramref name="launch"/>: the hunt is bound to it while it has no launch and is not judged yet, so a heartbeat of any other launch makes it unattested (<see cref="Attest"/>).</summary>
    public void BindLaunch(long account, string launch)
    {
        using var con = Con(account);
        con.Exec("UPDATE expeditions SET launch = ? WHERE account_id = $a AND launch IS NULL AND attestation IS NULL AND id = (SELECT MAX(id) FROM expeditions WHERE account_id = $a)", launch);
    }

    /// <summary>The judge of the heartbeat <paramref name="body"/> by its <paramref name="tag"/> (<see cref="Attestation.Header"/>), for the heartbeat's own transaction (<see cref="Heartbeat"/>'s `judge`), so the hunt judged is the
    /// latest, the one its harvests are filed under; null when there is nothing to judge, found by a read of <paramref name="con"/> outside a transaction that takes no write lock. A hunt is bound to the launch that opened it
    /// (<see cref="BindLaunch"/>), else to the launch of its first judged heartbeat, and stays attested while every later heartbeat comes from that launch and carries a valid tag of it with a higher number than the last; it is
    /// unattested for good after one that does not. The first heartbeat may lack a tag only while it brings nothing to a board (<paramref name="boards"/>: a harvest or a minigame score). A valid tag's flag bits stay with the hunt;
    /// the hunt keeps the mode it was first judged under. A heartbeat of a tutorial is judged only when it brings something to a board, and one that does with no hunt opens one as the connect does, unattested.
    /// Rebuilds the account's aggregates when the hunt becomes or stops being <see cref="Shadowed"/> on a server that enforces. <paramref name="line"/> gets the console line, to be written once the heartbeat is committed.</summary>
    Action<Db>? Attest(Db con, long account, Attestation a, Store.Credential? under, byte[] body, string? tag, bool boards, Action<string> line)
    {
        static object[]? Latest(Db db) => db.Rows("SELECT id, attestation, attested, tag_number, verdict_flags, launch FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") is [var r] ? r : null;
        static bool Unattested(object[] r) => r[1] is string && r[2] as long? == 0;  // for good
        if (!boards && latestTutorial.ContainsKey(account))
            return null;
        if (Latest(con) is var latest && (latest is null ? !boards : Unattested(latest)))
            return null;
        var launch = Store.LaunchOf(under);
        return c =>
        {
            if (Latest(c) is not { } row)
            {
                if (!boards)
                    return;
                var opened = c.Insert("INSERT INTO expeditions (account_id, location_id, start_ts, first_event, attestation, attested) VALUES ($a, ?, ?, ?, ?, 0)",
                                      connect["expedition"]!["lodge"], Clock(), LastEvent(c), Attestation.Name(a.Mode));  // no kill of it yet: no aggregate to rebuild
                line($"attestation: hunt {opened} of account {account} unattested (no hunt)");
                return;
            }
            if (Unattested(row))
                return;
            var (hunt, judged, wasAttested, lastNumber, oldFlags, bound) = ((long)row[0], row[1] as string, row[2] as long?, row[3] as long?, (row[4] as long?) ?? 0, row[5] as string);
            var mode = judged is null ? a.Mode : Attestation.ModeOf(judged);
            var binding = judged is null ? bound ?? launch : bound;
            string? why = null;
            (uint Number, uint Verdict)? read = null;
            if (!string.Equals(binding, launch, StringComparison.Ordinal))
                why = "other launch";
            else if (tag is null)
                why = judged is null && !boards ? null : "no tag";
            else if (launch is null || c.Rows("SELECT seed, payload FROM launch_seeds WHERE account_id = ? AND launch = ?", account, launch) is not [var seed]
                     || a.SecretOf((long)seed[1]) is not { } secret)
                why = "no launch key";
            else if ((read = Attestation.Read(secret, (byte[])seed[0], launch, body, tag)) is null)
                why = "bad tag";
            else if (lastNumber is { } last && read.Value.Number <= last)
                why = "replayed number";
            var valid = why is null && read is not null;
            var flags = oldFlags | (valid ? (long)(read!.Value.Verdict & Attestation.FlagBits) : 0);
            c.Exec("UPDATE expeditions SET attestation = ?, attested = ?, tag_number = COALESCE(?, tag_number), verdict = COALESCE(?, verdict), verdict_flags = ?, launch = ? WHERE account_id = $a AND id = ?",
                   Attestation.Name(mode), why is null ? 1 : 0, valid ? (long?)read!.Value.Number : null, valid ? (long?)read!.Value.Verdict : null, flags, binding, hunt);
            bool Shadow(long? attested, long f) => mode == AttestationMode.Enforce && (attested == 0 || f != 0);
            if (c.Shadow && Shadow(judged is null ? null : wasAttested, oldFlags) != Shadow(why is null ? 1 : 0, flags))
                Aggregates.Rebuild(c, account);
            if (why is not null)
                line($"attestation: hunt {hunt} of account {account} unattested ({why})");
            else if (oldFlags == 0 && flags != 0)
                line($"attestation: hunt {hunt} of account {account} flagged (verdict {flags:x})");
        };
    }

    /// <summary>The account's hunts judged unattested or flagged, newest first: hunt id, start and end (as stored), the mode it was judged under, attested (1/0), the OR of its flag bits, its last verdict and its launcher.</summary>
    public JsonArray Attestations(long account)
    {
        using var con = Con(account);
        return new JsonArray([.. con.Rows("SELECT id, start_ts, end_ts, attestation, attested, verdict_flags, verdict, launcher FROM expeditions WHERE account_id = $a AND attestation IS NOT NULL"
                                          + " AND (attested = 0 OR verdict_flags <> 0) ORDER BY id DESC")
            .Select(r => (JsonNode)new JsonObject
            {
                ["hunt"] = (long)r[0], ["start"] = Convert.ToDouble(r[1]), ["end"] = r[2] is DBNull ? null : Convert.ToDouble(r[2]), ["mode"] = r[3] as string, ["attested"] = r[4] as long?,
                ["flags"] = r[5] as long?, ["verdict"] = r[6] as long?, ["launcher"] = r[7] as string,
            })]);
    }
}
