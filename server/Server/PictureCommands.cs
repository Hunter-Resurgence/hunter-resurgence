using System.Text.Json.Nodes;
using Resurgence.Restore;

namespace Resurgence.Server;

/// <summary>The command-line words that write or delete pictures or delete accounts, and the commands that share their parsing (docs/server.md#picture-commands-and-the-running-server, #1863). One that writes runs in the command's own process only
/// while no server runs on the data folder (<see cref="ServerLock"/>); beside a running server the same words run inside it (<see cref="CommandRelay"/>), where the pictures' locks cover them.</summary>
public sealed class PictureCommand(bool writes, PictureCommand.Load load, Func<PictureCommand.Context, Task<int>> run)
{
    /// <summary>How the command's own process loads the state.</summary>
    public enum Load { State, ReadOnly, Import }

    public sealed record Context(State State, Func<Uploads> Uploads, Func<Claims> Claims, JsonObject Cfg, string DataDir, TextWriter Out, TextWriter Error);

    sealed class Refused(string message) : Exception(message);

    public bool Writes => writes;

    public Load Loading => load;

    static string Shown(string? text) => State.Printable(text, int.MaxValue, '?');  // client text on the operator's terminal

    /// <summary>The exit code. A refusal is one line on the error stream and code 1.</summary>
    public async Task<int> RunAsync(Context context)
    {
        try { return await run(context); }
        catch (Refused e)
        {
            context.Error.WriteLine(e.Message);
            return 1;
        }
        catch (Restorer.PicturesNotStoredException e)
        {
            context.Error.WriteLine(Shown(e.Message));
            return 1;
        }
        catch (OperationCanceledException) when (OperatorCommand.Stop.IsCancellationRequested)
        {
            context.Error.WriteLine("stopped: the server is stopping and the restore had not been written: run the command again after the restart");
            return 1;
        }
    }

    static PictureCommand Of(bool writes, Action<Context> run, Load load = Load.State) => new(writes, load, c => { run(c); return Task.FromResult(0); });

    /// <summary>Null for any other command, and for words that are not a usage of one of these (the command line prints the usage).</summary>
    public static PictureCommand? Parse(string[] words) =>
        words.Contains("--help") || words is not [var verb, .. var a] ? null
        : verb switch
        {
            "admin" => Admin(a),
            "review" => a is ["reports", ..] or ["diagnostics", _] or ["messages"] or ["messages", _, "dismiss"] ? null : a is ["shots", ..] ? Shots(a) : Review(a),
            "claim" => Claim(a),
            "import" => Import(a),
            _ => null,
        };

    static PictureCommand? Admin(string[] a)
    {
        // With the server stopped, `revoke --delete` runs alone and posts no Discord alert or evidence line (that Uploads has no Alert): read its output, a missing alert is no proof that nothing failed.
        if (a is ["revoke", .. var revocation])
        {
            if (AdminApi.ParseRevokeArgs(revocation) is not var (target, delete, force, apply, reason)) return null;
            return Of(apply, c =>
            {
                var done = c.Claims().Revoke(Account(c, target), delete, force, apply, reason, c.Uploads());
                foreach (var (kind, n) in done.Counts) c.Out.WriteLine($"{kind}: {n}");
                if (done.Status != 200) throw new Refused($"refused: {Shown(done.Message)}");
                c.Out.WriteLine(done.Message);
            });
        }
        if (a is ["avatar", "reset", var resetName])
            return Of(true, c =>
            {
                if (AdminApi.ResolveAccount(c.State, resetName) is not { } target || !c.State.Store.AccountExists(target)) throw new Refused($"no account {resetName}");
                c.Out.WriteLine(c.State.ResetAvatar(target));
            });
        if (a is not ["avatars", ..]) return null;
        if (a.Contains("--from-game"))
        {
            var apply = a.Contains("--apply");
            var chosen = a[1..].Where(x => x is not ("--from-game" or "--apply")).ToArray();
            if (chosen is not ([] or ["--account", _])) return null;
            return Of(apply, c =>
            {
                foreach (var line in c.State.BackfillGameAvatars(chosen.Length == 2 ? Account(c, chosen[1]) : null, apply)) c.Out.WriteLine(line);
                if (!apply) c.Out.WriteLine("dry run: nothing written; add --apply to write");
            }, Load.ReadOnly);
        }
        var dry = a.Contains("--dry-run");
        var rest = a[1..].Where(x => x != "--dry-run").ToArray();
        if (rest is not ([] or ["--account", _])) return null;
        return new(!dry, Load.State, async c =>
        {
            long? only = rest.Length == 2 ? Account(c, rest[1]) : null;
            foreach (var line in await c.State.SweepAvatars(PictureLinks.FromCfg(c.Cfg), only, dry)) c.Out.WriteLine(line);
            return 0;
        });
    }

    static long Account(Context c, string name) => AdminApi.ResolveAccount(c.State, name) ?? throw new Refused($"no account {name}");

    static PictureCommand? Claim(string[] a)
    {
        var keep = a is [_, _, "--keep-handle"];
        if (!(a.Length == 2 || keep)) return null;
        return Of(true, c =>
        {
            var done = c.Claims().Claim(Account(c, a[0]), a[1], useOldName: !keep, confirmOverwrite: true, byOperator: true);
            if (done.Kind != "restored") throw new Refused($"refused: {Shown(done.Message)}");
            c.Out.WriteLine(done.Message);
        });
    }

    // the zip's path is the second word: a command sent to the server names it in full (the relay's sender does that)
    static PictureCommand? Import(string[] a)
    {
        if (a is ["pictures", var zip, "--account", var who] && long.TryParse(who, out var target) && target > 0)
            return Of(true, c => Restored(() =>
            {
                var (report, avatar) = Restorer.ImportPictures(c.State, zip, target, c.DataDir, PictureLinks.FromCfg(c.Cfg));
                c.Out.WriteLine(report);
                c.Out.WriteLine($"avatar: {avatar}");
            }), Load.Import);
        long id = 0;
        var seen = a.Contains(TakeBackSeen);
        a = [.. a.Where(x => x != TakeBackSeen)];
        if (a.Length is not (2 or 4) || a[0] != "backup" || (a.Length == 4 && (a[2] != "--account" || !long.TryParse(a[3], out id) || id < 1)))
            return null;
        return Of(true, c => Restored(() =>
        {
            long? account = a.Length == 4 ? id : (bool?)c.Cfg["offline_mode"] != false ? c.State.LocalAccount : null;  // a local server has one account, the one the client connects as
            LookedAtTakeBack(c, account, a[1], seen);
            c.Out.Write(Restorer.Import(c.State, a[1], account, c.DataDir, PictureLinks.FromCfg(c.Cfg)).Report);
        }), Load.Import);
    }

    const string TakeBackSeen = "--take-back-seen";

    /// <summary>A restore onto an account that referral rewards were taken back from waits for the operator to say he has looked (<see cref="State.TakeBackNote"/>).</summary>
    static void LookedAtTakeBack(Context c, long? account, string zip, bool seen)
    {
        if (c.State.TakeBackNote(account, zip) is not { Count: > 0 } note) return;
        if (!seen) throw new Refused($"{string.Join('\n', note)}\nrefused: look at this, then run the command again with {TakeBackSeen}");
        c.Out.WriteLine(string.Join('\n', note));
    }

    static void Restored(Action import)
    {
        try { import(); }
        catch (RestoreException e) { throw new Refused($"refused: {Shown(e.Message)}"); }
        catch (Restorer.PicturesNotStoredException) { throw; }  // RunAsync says it as it is
        catch (Exception e) when (e is IOException or InvalidDataException) { throw new Refused($"cannot read: {Shown(e.Message)}"); }
    }

    // `review list | approve <id> | reject <id>`: 12 is a kept zip, c12 a claim, n2000000001 a rename, r2000000001-1a2b3c4d a refused zip
    static PictureCommand? Review(string[] a)
    {
        long id = 0;
        long? onlyAccount = null;
        if (Array.IndexOf(a, "--account") is var at and >= 0)
        {
            if (at + 1 >= a.Length || !long.TryParse(a[at + 1], out var account)) return null;
            onlyAccount = account;
            a = [.. a[..at], .. a[(at + 2)..]];
        }
        var isClaim = false;
        long? renameOf = null;  // n<request>: the rename of a held account
        string? refusedId = null;
        var reason = "";
        bool Id(string s)
        {
            if (s.Length > 1 && s[0] is 'r' or 'R' && s.Contains('-')) { refusedId = s.ToLowerInvariant(); return true; }
            if (s.Length > 1 && s[0] is 'n' or 'N' && long.TryParse(s[1..], out var renamed)) { renameOf = renamed; return true; }
            isClaim = s.Length > 1 && (s[0] is 'c' or 'C');
            return long.TryParse(isClaim ? s[1..] : s, out id);
        }
        if (a is ["reject", var r, .. var why] && Id(r)) reason = string.Join(' ', why);
        else if (!(a is ["list"] || (a is ["approve", var n, .. var opt] && opt.All(o => o is "--keep-handle" or TakeBackSeen) && Id(n)))) return null;
        // writes pictures: an approval of a kept zip or a claim, and every reject but that of a waiting rename
        return Of(a[0] == "approve" && renameOf is null && refusedId is null || a[0] == "reject" && renameOf is null, c =>
        {
            var state = c.State;
            var (uploads, claims) = (c.Uploads(), c.Claims());
            long? zipAccount = null;
            if (a[0] != "list" && !isClaim && refusedId is null && renameOf is null)
            {
                zipAccount = uploads.AccountOf(id);
                if (onlyAccount is { } want && uploads.WrongAccount(id, want) is { } wrong) throw new Refused($"refused: {wrong}");
            }
            else if (onlyAccount is not null) throw new Refused("--account is for kept zips, not for list, claims or refused zips");
            switch (a[0])
            {
                case "list":
                    var kept = uploads.List();
                    foreach (var p in kept)
                    {
                        c.Out.WriteLine($"{p.Id}\taccount {p.Account}\tuser id {p.UserId}\thandle {Shown(p.Handle ?? "(unreadable)")}\t{DateTimeOffset.FromUnixTimeSeconds(p.Ts):u}\t{(p.SteamMatch ? "steam id matches" : "steam id does not match")}\t{Shown(p.Note)}");
                        if (uploads.KeptZip(p.Id) is { } listedZip)
                            foreach (var line in state.TakeBackNote(p.Account, listedZip)) c.Out.WriteLine($"  {line}");
                    }
                    var waiting = claims.Waiting();
                    var refusedZips = uploads.ListRefused();
                    foreach (var z in refusedZips)
                        c.Out.WriteLine($"{z.Id}\trefused\taccount {z.Account}\thandle {Shown(z.Handle ?? "(deleted)")}\t{DateTimeOffset.FromUnixTimeSeconds(z.Ts):u}\t{z.Size} bytes\t{Shown(z.Reason)}");
                    foreach (var w in waiting)
                        c.Out.WriteLine($"c{w.Id}\tclaim\taccount {w.Account}\tarchived {w.Uid}\thandle {Shown(w.Handle)}\thunterscore {w.Hunterscore}\t{DateTimeOffset.FromUnixTimeSeconds(w.Ts):u}\t{(w.BackupRestored ? "backup restored\t" : "")}{Shown(w.Note)}"
                                        + (w.EarlierBan is { } earlier ? $"\tsteam id banned before: {earlier}" : "")
                                        + (w.BannedOwner is { } owner ? $"\tprofile of BANNED account {owner}" : ""));
                    var banTries = state.Store.BanAttempts();
                    foreach (var (steam, attempts, last) in banTries)
                        c.Out.WriteLine($"banned\tsteam id {steam}\taccount {state.Store.AccountBySteam(steam)?.ToString() ?? "none"}\t{attempts} sign-in attempts\tlast {DateTimeOffset.FromUnixTimeSeconds(last):u}");
                    var renames = state.Store.WaitingRenames();
                    foreach (var w in renames)
                        c.Out.WriteLine($"n{w.Id}\trename\taccount {w.Account}\thandle {w.Old} -> {w.New}\t{DateTimeOffset.FromUnixTimeSeconds(w.Ts):u}\theld account");
                    var holds = state.Store.Lines();
                    foreach (var line in holds) c.Out.WriteLine(line);
                    var locks = state.Store.LockLines();
                    foreach (var line in locks) c.Out.WriteLine(line);
                    if (kept.Count + waiting.Count + refusedZips.Count + banTries.Count + renames.Count + holds.Count + locks.Count == 0) c.Out.WriteLine("nothing waits for review");
                    break;
                case "approve":
                    if (renameOf is { } renaming)  // the request's own number, never an account's
                    {
                        if (state.Store.WaitingRenames(renaming).SingleOrDefault() is not { } wanted) throw new Refused($"no waiting rename n{renaming}");
                        var result = Handles.Decide(state, wanted.Account, wanted.New, wanted.Ts, con => Holds.Take(con, renaming, wanted.New), claims);
                        if (result != "ok") throw new Refused(result == "stale" ? $"refused: n{renaming} is decided, or the player has renamed himself since he asked; reject it to drop it" : $"refused: the rename of account {wanted.Account} to {wanted.New} is not possible now ({result}); it stays waiting, reject it to drop it");
                        c.Out.WriteLine($"approved n{renaming}: account {wanted.Account} is now {wanted.New}, its own-rename cooldown runs from the request");
                        break;
                    }
                    if (refusedId is not null) throw new Refused("a refused zip cannot be approved: reject it to delete it");
                    var keep = a.Contains("--keep-handle");
                    if (isClaim)
                    {
                        var claimed = claims.Approve(id, keep);
                        if (claimed.Kind != "restored") throw new Refused($"refused: {Shown(claimed.Message)}");
                        c.Out.WriteLine(claimed.Message);
                        break;
                    }
                    if (uploads.KeptZip(id) is { } keptZip) LookedAtTakeBack(c, zipAccount, keptZip, a.Contains(TakeBackSeen));
                    var done = uploads.Approve(id, keepHandle: keep);
                    if (done.Kind != "restored") throw new Refused($"refused: {Shown(done.Message)}");
                    c.Out.WriteLine($"approved {id}, account {zipAccount}");
                    c.Out.WriteLine(done.Message);
                    c.Out.Write(done.Report);
                    break;
                default:
                    if (renameOf is { } declined)
                    {
                        if (!state.Store.RejectRename(declined)) throw new Refused($"no waiting rename n{declined}");
                        c.Out.WriteLine($"rejected n{declined}: the account keeps its name and may rename again");
                        break;
                    }
                    if (refusedId is not null)
                    {
                        if (!uploads.RejectRefused(refusedId)) throw new Refused($"no refused zip {refusedId}");
                        c.Out.WriteLine($"rejected {refusedId}: the refused zip is deleted");
                        break;
                    }
                    if (isClaim)
                    {
                        if (!claims.Reject(id, reason)) throw new Refused($"no waiting claim c{id}");
                        c.Out.WriteLine($"rejected c{id}: the player has the reason in the inbox");
                        break;
                    }
                    if (!uploads.Reject(id, reason)) throw new Refused($"no kept zip {id}");
                    c.Out.WriteLine($"rejected {id}, account {zipAccount}: the zip and its row are deleted");
                    break;
            }
        });
    }

    static PictureCommand? Shots(string[] a)
    {
        var json = a.Contains("--json");
        a = [.. a.Where(x => x != "--json")];
        if (!(a is ["shots"] or ["shots", "account", _] or ["shots", _, "save", _] or ["shots", _, "approve"] or ["shots", _, "approve", _] or ["shots", _, "reject"])) return null;  // `approve <kill id> --gallery` has five words: a usage error
        long[]? ids = a is ["shots"] or ["shots", "account", _] ? [] : State.ParseShotIds(a[1]);
        var gallery = a is [_, _, "approve", "--gallery"];
        var kill = a is [_, _, "approve", var word] && !gallery ? word : null;  // `approve <kill id>`: one id only
        long? killId = long.TryParse(kill, out var n) ? n : null;
        if (ids is null || (kill != null && (killId is null || ids.Length != 1)) || (a is [_, _, "save", _] && ids.Length != 1)) return null;
        var approve = a is [_, _, "approve", ..];
        return new(approve || a is [_, _, "reject"], Load.State, c =>  // a rejection of a published picture deletes it
        {
            var state = c.State;
            if (a is ["shots"] or ["shots", "account", _])
            {
                var rows = state.ListShots(a.Length == 3 ? Account(c, a[2]) : null);
                static string Time(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("u");
                if (json)
                {
                    c.Out.WriteLine(State.ShotsJson(rows).ToJsonString());
                    return Task.FromResult(0);
                }
                foreach (var r in rows)
                    c.Out.WriteLine($"{r.Id}\taccount {r.Account}\thandle {r.Handle}\t{Time(r.Ts)}\t{r.State}{(r.Imported ? " imported" : "")}\t{r.Size} bytes\t{Shown(r.Name)}\t{r.Path ?? "-"}\t"
                                    + (r.Proposed is { } p ? $"proposed kill {p.Kill}: {p.Animal}, {p.Reserve}, {Time(p.Time)}, score {p.Score}{(p.HasPicture ? ", has a picture" : "")}" : "no proposed kill")
                                    + (r.Candidates.Count > 0 ? "\tfits: " + string.Join("; ", r.Candidates.Select(k => $"kill {k.Kill} ({k.Animal}, {k.Reserve}, {Time(k.Time)}{(k.HasPicture ? ", has a picture" : "")})")) : ""));
                if (rows.Count == 0) c.Out.WriteLine("no trophy shots wait for review");
                return Task.FromResult(0);
            }
            if (a[2] == "save")
            {
                var id = ids[0];
                if (state.ShotPath(id) is not { } path) throw new Refused($"no kept picture {id}");
                try { File.Copy(path, a[3]); }
                catch (IOException e) { throw new Refused($"cannot write {a[3]}: {e.Message}"); }
                c.Out.WriteLine($"{id} saved to {a[3]}");
                return Task.FromResult(0);
            }
            var refused = state.ReviewShots(ids, approve, killId, gallery, (id, why) =>
            {
                if (why is null) c.Out.WriteLine(!approve ? $"{id} rejected" : gallery ? $"{id} approved: it is a picture in the player's gallery now, with no kill" : $"{id} approved: it is the trophy shot of its kill now");
                else c.Error.WriteLine(ids.Length > 1 ? $"{id} refused: {why}" : approve ? $"refused: {why}" : why);
            });
            return Task.FromResult(refused > 0 ? 1 : 0);
        });
    }
}
