using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Resurgence.Server;

public static class DbBackup
{
    // The databases of data_dir the server opens itself (Program.cs, Replay.cs: state.db); anything else there, like an
    // operator's safety copy or the claims archive (archive_db), is not copied (#1125, docs/deploy.md).
    // So the operator keeps his own copy of the claims archive elsewhere: without one it is lost with the disk.
    internal static readonly string[] Databases = ["state.db"];

    // the HResult of opening a lock file another run holds: ERROR_SHARING_VIOLATION on Windows, on Linux the errno of flock (EAGAIN)
    static readonly int SharingViolation = OperatingSystem.IsWindows() ? -2147024864 : 11;

    /// <summary>`backup &lt;folder&gt; [keep] [--offsite]`: 0, 1 for a wrong command line, 2 when an upload failed (Program.cs: 3 when settings.json cannot be read with --offsite, so compose's loop never takes it for an image from before --offsite).
    /// The bucket is used only with --offsite and a `backup_store` block; `open` makes its store (tests pass theirs) and its `keep_local` replaces `keep`.
    /// With --offsite the run checks in with the error tracking service (CheckIn), which changes no exit code.</summary>
    public static int Command(IEnumerable<string> args, string dataDir, JsonObject cfg, TextWriter output, TextWriter error, Func<R2Config, IBackupStore>? open = null, HttpClient? http = null)
    {
        var words = args.ToList();
        var offsite = words.Remove("--offsite");
        if (words.Count is not (1 or 2))
        {
            error.WriteLine("usage: backup <folder> [keep, default 7] [--offsite]");
            return 1;
        }
        var block = offsite ? BackupStoreConfig.Parse(cfg["backup_store"]) : null;
        var store = block is null ? null : (open ?? (c => new R2BackupStore(c)))(block.Store);
        Action<string, bool>? checkIn = offsite ? (monitor, ok) => CheckIn.Send(cfg, monitor, ok, output, error, http) : null;
        return Run(dataDir, words[0], block?.KeepLocal ?? (words.Count == 2 ? int.Parse(words[1], CultureInfo.InvariantCulture) : 7), store, cfg, output, error, http, checkIn);
    }

    // A consistent copy of each of Databases (VACUUM INTO, not a file copy: ADR 0001) as <name>-<yyyyMMdd>.db in
    // <folder>; only the newest <keep> copies of each database stay. Safe while the server runs, and safe to kill (a container
    // stop): the copy is made as <copy>.part and renamed over the finished one, so a day's copy is the whole old one or the whole
    // new one, never half (#1308). Only <name>-<8 digits>.db counts for <keep>: an operator's copy in the folder is never
    // deleted (#1316). One run at a time per folder (a lock file): a second one fails instead of renaming a half-written
    // copy; a run that fails removes its own .part. With a store the copies then go to the bucket under the same lock (Upload), and <keep> is keep_local:
    // the copies beyond it go only when the bucket is proven to hold them (Prune), never by the plain rotation, which would delete what an outage left unverified.
    // `checkIn` is told how the run went (docs/deploy.md#monitoring): `backup` once the copies are made, `backup-offsite` once the uploads are, before the pruning; a run another one's lock refuses says nothing.
    public static int Run(string dataDir, string folder, int keep, IBackupStore? store = null, JsonObject? cfg = null, TextWriter? output = null, TextWriter? error = null, HttpClient? http = null,
        Action<string, bool>? checkIn = null)
    {
        output ??= Console.Out;
        using var _ = Lock(folder, Copied);
        var day = DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var copies = 0;
        try
        {
            foreach (var db in Databases.Select(d => Path.Combine(dataDir, d)).Where(File.Exists))
            {
                var name = Path.GetFileNameWithoutExtension(db);
                var copy = Path.Combine(folder, $"{name}-{day}.db");
                var part = copy + ".part";
                foreach (var stale in Directory.GetFiles(folder, name + "-????????.db.part*")) File.Delete(stale);  // what a killed run of any day left: the copy and the journal SQLite keeps beside it
                try
                {
                    using (var con = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False"))
                    {
                        con.Open();
                        using var cmd = con.CreateCommand();
                        cmd.CommandText = "VACUUM INTO $to";
                        cmd.Parameters.AddWithValue("$to", part);
                        cmd.ExecuteNonQuery();
                    }
                    File.Delete(copy + OffsiteMarker.Suffix);  // before the new bytes take the name: the old copy's proof never covers them, even with the same length and mtime
                    File.Move(part, copy, overwrite: true);
                }
                catch
                {
                    foreach (var left in Directory.GetFiles(folder, Path.GetFileName(part) + "*")) File.Delete(left);  // a full disk: not left until the next run
                    throw;
                }
                output.WriteLine($"backup: {copy}");  // before the rotation: a failed one leaves the line beside its error
                if (store is null)
                    foreach (var old in Dailies(folder, name).Skip(keep)) Remove(old);
                if (File.Exists(copy)) copies++;  // the rotation takes the new one too when `keep` later-dated files exist
            }
        }
        catch
        {
            Copied(false);
            throw;
        }
        Copied(copies > 0);
        if (store is null) return 0;
        HashSet<string> failed = [];
        var code = 2;
        try { code = Upload(store, folder, cfg ?? [], output, error ?? Console.Error, http, failed); }
        finally
        {
            if (copies > 0) checkIn?.Invoke("backup-offsite", code == 0);  // without a copy, Copied said error already
        }
        Prune(store, folder, keep, day, failed, output);
        return code;

        void Copied(bool ok)
        {
            checkIn?.Invoke("backup", ok);
            if (!ok && store is not null) checkIn?.Invoke("backup-offsite", false);  // no copy of this run, nothing of it can be in the bucket
        }
    }

    // one run at a time per folder
    static FileStream Lock(string folder, Action<bool> copied)
    {
        try
        {
            Directory.CreateDirectory(folder);
            return new FileStream(Path.Combine(folder, "backup.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception e)
        {
            if (e is not IOException || e.HResult != SharingViolation) copied(false);  // another run holds it: that one reports if it has --offsite, else the day shows as missed
            throw;
        }
    }

    // The daily copies <name>-<8 digits>.db<tail> of the folder, newest first. GetFiles' ? also matches no character (state-1.db), so the tag is checked here
    static IEnumerable<string> Dailies(string folder, string name, string tail = "") =>
        Directory.GetFiles(folder, $"{name}-????????.db{tail}").Where(f => Path.GetFileName(f)[(name.Length + 1)..^(".db".Length + tail.Length)] is { Length: 8 } tag && tag.All(char.IsAsciiDigit)).OrderDescending();

    static void Remove(string copy)
    {
        File.Delete(copy + OffsiteMarker.Suffix);  // first: a copy left without its marker is only checked again
        File.Delete(copy + OffsiteMarker.Suffix + ".tmp");  // what a killed marker write left
        File.Delete(copy);
    }

    /// <summary>The newest `keepLocal` daily copies stay, verified or not, and so does the day's (a later-dated file, a clock that ran ahead, would otherwise push it out; the staging reset reads it);
    /// an older one is deleted only when <see cref="OffsiteMarker.Verified"/> answers true now, with its own fresh Stat (#1872):
    /// a Stat that throws keeps it, and so does a copy whose upload failed in this run (`failed`: its marker may not have been invalidated, Send). Verified compares the file with its marker after the Stat, so a copy changed meanwhile stays.
    /// Then the markers whose copy is gone go.</summary>
    static void Prune(IBackupStore store, string folder, int keepLocal, string day, HashSet<string> failed, TextWriter output)
    {
        foreach (var name in Databases.Select(Path.GetFileNameWithoutExtension))
        {
            foreach (var old in Dailies(folder, name!).Skip(keepLocal).Where(f => Path.GetFileName(f) != $"{name}-{day}.db"))
            {
                var verified = !failed.Contains(old) && OffsiteMarker.Verified(store, old);
                if (verified) Remove(old);
                output.WriteLine(verified ? $"backup prune: removed {Path.GetFileName(old)}" : $"backup prune: kept {Path.GetFileName(old)}: not verified in the bucket");
            }
            foreach (var tail in new[] { OffsiteMarker.Suffix, OffsiteMarker.Suffix + ".tmp" })
                foreach (var marker in Dailies(folder, name!, tail))
                    if (!File.Exists(marker[..^tail.Length])) File.Delete(marker);
        }
    }

    /// <summary>Every daily copy of the folder the bucket is not proven to hold (<see cref="OffsiteMarker.Verified"/>), newest first, goes up as `backups/&lt;name&gt;-&lt;yyyymmdd&gt;-&lt;HHmmss of its last write, UTC&gt;.db` and is checked with a Stat;
    /// then its marker is written. A failure is logged, never stops the other copies and never changes or deletes a copy (only a marker that does not prove its bytes); all of them go in one alert at the end (`review_webhook`).
    /// 2 when one failed; the copies that failed are added to `failed`.</summary>
    internal static int Upload(IBackupStore store, string folder, JsonObject cfg, TextWriter output, TextWriter error, HttpClient? http = null, HashSet<string>? failed = null)
    {
        List<string> alerts = [];
        failed ??= [];
        foreach (var copy in Databases.SelectMany(d => Dailies(folder, Path.GetFileNameWithoutExtension(d))))
        {
            var file = Path.GetFileName(copy);
            long length = 0;
            string? why;
            try  // everything about one copy, its file's metadata too: a copy that vanished or cannot be read is that copy's failure
            {
                if (OffsiteMarker.Verified(store, copy)) continue;
                var info = new FileInfo(copy);
                length = info.Length;
                if (length > BackupStores.MaxSinglePut)
                {
                    error.WriteLine($"backup upload skipped: {file}: {length} bytes is over the single-PUT limit ({BackupStores.MaxSinglePut} bytes)");
                    alerts.Add(Alert("Backup too big for one upload", ("file", file), ("size", length), ("limit", BackupStores.MaxSinglePut)));
                    failed.Add(copy);
                    continue;
                }
                why = Send(store, copy, info, output);
            }
            catch (Exception e) { why = $"{e.GetType().Name}: {e.Message}"; }  // R2Exception never holds a key, the secret or a signature; any other is a local one
            if (why is null)
            {
                if (length >= BackupStores.WarnSize) alerts.Add(Alert("Backup near the upload limit", ("file", file), ("size", length), ("limit", BackupStores.MaxSinglePut)));
                continue;
            }
            why = why.Length > 200 ? why[..200] : why;
            error.WriteLine($"backup upload failed: {file}: {why}");
            alerts.Add(Alert("Backup upload failed", ("file", file), ("why", why)));
            failed.Add(copy);
        }
        if (alerts.Count > 0)
        {
            var (text, n) = (alerts[0], 1);
            for (; n < alerts.Count && text.Length + alerts[n].Length < 1900; n++) text += "\n\n" + alerts[n];  // a webhook message holds 2000 characters
            if (n < alerts.Count) text += $"\n\nand {alerts.Count - n} more in the log";
            // Task.Run: Post awaits without ConfigureAwait(false), so a blocking wait on a caller's synchronization context (a test runner's) could deadlock; the console process has none
            if (Task.Run(() => Alerts.Post(cfg, "review_webhook", new { content = text }, http)).GetAwaiter().GetResult() is { } notSent) error.WriteLine($"backup alert not sent: {notSent}");
        }
        return failed.Count > 0 ? 2 : 0;

        static string Alert(string title, params (string, object?)[] fields) => Alerts.Text("\U0001F4BE", title, "docker compose logs --tail 50 server-backup", fields);
    }

    // one copy up and checked; null when the bucket holds it, else why not
    static string? Send(IBackupStore store, string copy, FileInfo info, TextWriter output)
    {
        string md5;
        using (var f = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan)) md5 = Convert.ToHexStringLower(MD5.HashData(f));
        // a marker for other bytes (a copy replaced with its length and mtime kept) would prove the bucket's old object for this file at a later prune: gone before anything is sent, and so is one that cannot be
        // read now (it may be readable at the prune). One that matches stays, so an outage does not cost the proof of a copy the bucket holds. A delete that fails is this copy's failure: not pruned in this run.
        if (OffsiteMarker.Read(copy) is not { } proof || proof.Md5 != md5 || proof.Length != info.Length) File.Delete(copy + OffsiteMarker.Suffix);
        var key = OffsiteMarker.KeyOf(copy, info.LastWriteTimeUtc);
        var put = store.Put(key, copy, md5);  // false: the key exists (a copy of the same second, or our own try that landed): the Stat decides
        var got = store.Stat(key);
        if (got is null) return put ? "the bucket has no object after the upload" : "the bucket refused the key but has no object under it";
        if (got.Length != info.Length || got.Md5 != md5)
            return put ? $"the bucket answers {got.Length} bytes, md5 {(got.Md5 == md5 ? "equal" : "different")}, after the upload" : "the key exists with other bytes";
        new OffsiteMarker(key, info.Length, md5, info.LastWriteTimeUtc, DateTime.UtcNow).Write(copy);
        output.WriteLine($"backup upload: {key} {info.Length} bytes md5 ok");
        return null;
    }
}
