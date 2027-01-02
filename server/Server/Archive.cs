// The operator's archive of public profiles (archive.db, made elsewhere and copied into the data folder; docs/server.md#archive-claims).
// Read only: the server never writes it and no route serves it. A missing file means the feature is off.
// Its format: `meta(key, value)` with `format` = `1`; `player(uid, handle, hostname, hunterscore)`, `hostname` the handle in lower case, unique, the lookup key; `reply(uid, path, endpoint, params, status, body)`,
// the replies a public-mode backup zip of that player would hold, file by file.
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Resurgence.Restore;

namespace Resurgence.Server;

/// <summary>An archived player and what a claim could restore: the counts are what <see cref="Importer.FromReplies"/> reads from the saved replies
/// (all zero and false when they cannot be read).</summary>
public sealed record ArchivedPlayer(long Uid, string Handle, long Hunterscore, int Items, int Trophies, int Lodges, bool Skills, bool Statistics, bool Achievements, bool SkillsEstimated = false);

public sealed class Archive(string path)
{
    /// <summary>The archive file exists. Checked at every call, so a file copied in while the server runs is used at once.</summary>
    public bool Enabled => File.Exists(path);

    SqliteConnection Open()
    {
        var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        con.Open();
        return con;
    }

    /// <summary>The player whose handle is `name` in any case (exact, no part of a name); null when none, or when there is no archive.</summary>
    public ArchivedPlayer? Find(string name) => Enabled ? One("hostname = $k", name.ToLowerInvariant()) : null;

    /// <summary>The user id of the player whose handle is `name` in any case, without reading the profile (a name check, not a lookup); null when none, or when there is no archive.</summary>
    public long? UidOf(string name)
    {
        if (!Enabled) return null;
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT uid FROM player WHERE hostname = $k";
        cmd.Parameters.AddWithValue("$k", name.ToLowerInvariant());
        return cmd.ExecuteScalar() as long?;
    }

    /// <summary>The handle of the player with this user id, without reading the profile; null when none, or when there is no archive.</summary>
    public string? HandleOf(long uid)
    {
        if (!Enabled) return null;
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT handle FROM player WHERE uid = $u";
        cmd.Parameters.AddWithValue("$u", uid);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>The player with this user id (the operator's way in); null when none.</summary>
    public ArchivedPlayer? Find(long uid) => Enabled ? One("uid = $k", uid) : null;

    ArchivedPlayer? One(string where, object key)
    {
        long uid, score;
        string handle;
        using (var con = Open())
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = $"SELECT uid, handle, hunterscore FROM player WHERE {where}";
            cmd.Parameters.AddWithValue("$k", key);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            (uid, handle, score) = (r.GetInt64(0), r.GetString(1), r.GetInt64(2));
        }
        try
        {
            var m = Importer.FromReplies(uid.ToString(System.Globalization.CultureInfo.InvariantCulture), handle, Replies(uid)).Model;
            var estimated = m.Skills is null && m.Stats?.HasSkillCounts() == true;  // a claim without a Skill/list estimates tracking and spotting from the statistics (Restorer)
            return new(uid, handle, score, m.Items.Count, m.Trophies.Count, m.Lodges.Count, m.Skills is not null || estimated, m.Stats is not null, m.Achievements.Count > 0, estimated);
        }
        catch (RestoreException)  // replies over a zip's caps: the player is listed, nothing of it can be restored
        {
            return new(uid, handle, score, 0, 0, 0, false, false, false);
        }
    }

    /// <summary>Every saved reply of the player, as a public-mode backup zip would hold them. A row whose params are not a JSON object of strings is skipped.</summary>
    public IReadOnlyList<ArchivedReply> Replies(long uid)
    {
        var rows = new List<ArchivedReply>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT path, endpoint, params, status, body FROM reply WHERE uid = $u";
        cmd.Parameters.AddWithValue("$u", uid);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            Dictionary<string, string>? ps;
            try { ps = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(2)); }
            catch (JsonException) { continue; }
            if (ps is not null) rows.Add(new(r.GetString(0), r.GetString(1), ps, r.GetInt32(3), r.GetFieldValue<byte[]>(4)));
        }
        return rows;
    }

    /// <summary>How many replies the archive holds of the player, the unreadable ones included: <see cref="Replies"/> returns fewer when it had to skip a row (#1337: a lodge the admin renumber could not see).</summary>
    public long ReplyCount(long uid)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM reply WHERE uid = $u";
        cmd.Parameters.AddWithValue("$u", uid);
        return (long)cmd.ExecuteScalar()!;
    }
}
