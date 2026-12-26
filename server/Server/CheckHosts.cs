// `check-hosts [--allow <name or source>]...`: before turning direct mode on (docs/server.md#the-game-without-the-player-kit), what the game would be served that names a host: the files of the
// mirror folders a direct request can be answered from, the operator's data files (`catalogue.json`, `avatars.json`, `challenges.json`), and the stored links (the accounts' avatar links, the restored profiles, the trophy rows). Counts and sources only,
// never the content; the database is opened read-only. A body is text or not as the reply rewrite decides it (<see cref="DirectHost.IsText"/>, with the Content-Type the server sends).
// The canonical host is counted per written form in the text the rewrite covers; inside a body the rewrite skips it is listed per source; every other name that holds the canonical one, or
// that is under the registrable domain of `game_web_host` or `game_direct_host`, is listed with its count and sources; and every `http://` address on a game host. Exit 1 for a skipped body
// or another name that `--allow` does not name.
// Known limits, so exit 0 is no proof: a host name written as \u002F, \x2F or %252F, or with a leading dot, is not rewritten (it is listed as another name, each needing a decision
// before direct mode is turned on), and the install's archive files are not read.
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Resurgence.Server;

public static class CheckHosts
{
    const int ListedSources = 10;
    const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    static readonly string[] Forms = ["launch", "https", "http", "json_https", "json_http", "encoded_https", "encoded_http", "relative", "bare"];
    static readonly Regex PercentEscape = new("%[0-9a-f]{2}", Options);
    /// <summary>A host-like name, with a leading `.` or `*.` (a cookie's `Domain`, a policy's wildcard) kept.</summary>
    static readonly Regex Name = new(@"(?<![a-z0-9.*-])(?:\*\.|\.)?[a-z0-9-]+(?:\.[a-z0-9-]+)+", Options);

    sealed class Found
    {
        readonly Dictionary<string, (int Count, SortedSet<string> Sources)> rows = [];
        public int Count => rows.Count;
        public IEnumerable<string> Keys => rows.Keys;

        public void Note(string key, string source, int times = 1)
        {
            var (count, sources) = rows.TryGetValue(key, out var seen) ? seen : (0, new SortedSet<string>(StringComparer.Ordinal));
            sources.Add(source);
            rows[key] = (count + times, sources);
        }

        public void Write(TextWriter output, string title, Func<string, string> mark)
        {
            output.WriteLine(rows.Count == 0 ? $"{title}: none" : $"{title}:");
            foreach (var (key, (count, sources)) in rows.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                output.WriteLine($"  {key} {count}{mark(key)} in {string.Join(", ", sources.Take(ListedSources))}{(sources.Count > ListedSources ? $" and {sources.Count - ListedSources} more" : "")}");
        }
    }

    /// <summary>`allow`: the names and sources `--allow` gave. db: the server's `state.db`, read-only (null: no stored links). The exit code: 0, or 1 when something the rewrite does not cover is not allowed.</summary>
    public static int Run(Replay.Game game, string? db, IReadOnlyCollection<string> allow, TextWriter output)
    {
        var canonical = game.GameWeb;
        var direct = ((string?)game.Cfg["game_direct_host"])?.ToLowerInvariant();
        var whole = DirectHost.Whole(canonical);
        var form = new Regex($@"(?:(?<launch>{Regex.Escape(ProtocolLiterals.LaunchScheme)}://)|(?<https>https://)|(?<http>http://)|(?<json_https>https:\\/\\/)|(?<json_http>http:\\/\\/)"
                             + $@"|(?<encoded_https>https%3A%2F%2F)|(?<encoded_http>http%3A%2F%2F)|(?<relative>//))?{whole}", Options);
        var bounded = new Regex(whole, Options);
        // ponytail: the registrable domain is the last two labels; a suffix such as co.uk needs the public suffix list
        var domains = new[] { canonical, direct }.OfType<string>().Select(h => string.Join('.', h.Split('.')[^2..])).Distinct().ToList();
        var gameHosts = Replay.HostKeys.Select(k => ((string)game.Cfg[k]!).ToLowerInvariant()).Append(direct).OfType<string>().Distinct();
        var plain = new Regex($"http://(?:{string.Join('|', gameHosts.Select(DirectHost.Whole))})", Options);

        var forms = Forms.ToDictionary(f => f, _ => 0);
        Found skipped = new(), others = new(), http = new();
        foreach (var (source, body, text) in Bodies(game, db))
        {
            var content = Encoding.Latin1.GetString(body);
            if (text)
                foreach (Match m in form.Matches(content))
                    forms[Forms.First(f => f == "bare" || m.Groups[f].Success)]++;
            else if (bounded.Count(content) is var n and > 0)
                skipped.Note(source, source, n);
            foreach (Match m in Name.Matches(PercentEscape.Replace(content, " ")))  // `%2Fapi.<domain>` names `api.<domain>`
            {
                var name = m.Value.ToLowerInvariant();
                var bare = name.TrimStart('*').TrimStart('.');
                if (name != canonical && name != direct
                    && (name.Contains(canonical, StringComparison.Ordinal) || domains.Any(d => bare == d || bare.EndsWith("." + d, StringComparison.Ordinal))))
                    others.Note(name, source);
            }
            foreach (Match m in plain.Matches(content))
                http.Note(m.Value.ToLowerInvariant(), source);
        }

        output.WriteLine($"{canonical}: the game web host, rewritten to {direct ?? "(game_direct_host unset)"} in each form but the launch URL's, in text bodies and headers");
        foreach (var (f, n) in forms)
            output.WriteLine($"  {f,-14} {n}");
        var allowed = allow.Select(a => a.ToLowerInvariant()).ToHashSet();
        string Mark(string key) => allowed.Contains(key.ToLowerInvariant()) ? " (allowed)" : "";
        skipped.Write(output, $"{canonical} inside bodies the rewrite skips (not text: served as they are)", Mark);
        others.Write(output, "other names that hold it or are under the same domain, not rewritten", Mark);
        http.Write(output, "http:// addresses on a game host", _ => "");
        return skipped.Keys.Concat(others.Keys).All(k => allowed.Contains(k.ToLowerInvariant())) ? 0 : 1;
    }

    /// <summary>Each body and header text the game may be served that the check reads, with where it is from and whether the rewrite treats it as text.</summary>
    static IEnumerable<(string Source, byte[] Body, bool Text)> Bodies(Replay.Game game, string? db)
    {
        // the folders a direct request is answered from: the game web host's, and those of the hosts the path mapping moves its requests to (NewBuild)
        foreach (var host in new[] { game.GameWeb, game.Gs, game.Api }.Distinct())
        {
            var mirror = Path.Combine(game.MirrorDir, host);
            if (!Directory.Exists(mirror)) continue;
            foreach (var file in Directory.EnumerateFiles(mirror, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var body = File.ReadAllBytes(file);
                yield return ($"mirror/{host}/{Path.GetRelativePath(mirror, file).Replace('\\', '/')}", body, DirectHost.IsText(Replay.ContentType(Path.GetFileName(file)), body));
            }
        }
        foreach (var name in new[] { "catalogue.json", "avatars.json", "challenges.json" })
            if (Replay.DataPath(game.Cfg, name) is { } path && File.Exists(path))
            {
                var body = File.ReadAllBytes(path);
                yield return ($"data {name}", body, DirectHost.IsText("application/json", body));
            }
        if (db is null) yield break;
        using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());  // never migrated, never written
        con.Open();
        foreach (var (source, sql) in new[]
                 {
                     ("accounts.avatar_url", "SELECT json_extract(account, '$.avatar_url') FROM accounts WHERE json_extract(account, '$.avatar_url') IS NOT NULL"),
                     ("profile.body", "SELECT body FROM profile"), ("trophies.node", "SELECT node FROM trophies"),
                 })
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
                yield return (source, Encoding.UTF8.GetBytes(rows.GetString(0)), true);  // JSON replies: rewritten
        }
    }
}
