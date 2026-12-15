using System.Diagnostics;
using System.Security.Cryptography;

namespace Resurgence.Server;

/// <summary>`admin backups-check`: the keys of the `backup_store` block against the bucket itself: put a small probe `backups/check-&lt;yyyymmdd&gt;-&lt;HHmmss&gt;-&lt;random&gt;.txt`, read its head (size and MD5), get it back, list the prefix, then try to delete it.
/// A refused delete is the wanted answer (the bucket lock is active); an accepted one means no key is protected and exits 2. The probe stays in the bucket until the lifecycle rule expires it. A line is `ok` or `FAILED` with the step and the HTTP status or S3 error code,
/// never a key, the secret or a signature. Exit code 0 when every step passed, 1 without the block, 2 when a step failed or the delete was accepted.</summary>
public static class BackupCheck
{
    public static int Run(BackupStoreConfig? config, TextWriter output, TextWriter error, IBackupStore? store = null, Func<DateTime>? clock = null)
    {
        if (config is null)
        {
            output.WriteLine("backups-check: settings.json has no backup_store block: the backups stay on the local disk, nothing to check");
            return 1;
        }
        store ??= new R2BackupStore(config.Store);
        output.WriteLine($"backups-check: {config.Store.Endpoint.Host}, bucket {config.Store.Bucket}");
        var key = $"backups/check-{(clock ?? (() => DateTime.UtcNow))():yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.txt";
        var bytes = RandomNumberGenerator.GetBytes(256);
        var md5 = Convert.ToHexStringLower(MD5.HashData(bytes));
        var dir = Directory.CreateTempSubdirectory("backups-check");
        var step = "";
        try
        {
            var probe = Path.Combine(dir.FullName, "probe");
            var back = Path.Combine(dir.FullName, "back");
            File.WriteAllBytes(probe, bytes);
            var passed = Step("put", () => store.Put(key, probe, md5) ? (true, "") : (false, "the probe key exists already"))
                && Step("head", () => store.Stat(key) is { } info
                    ? (info.Length == bytes.Length && info.Md5 == md5, $"{info.Length} bytes, md5 {(info.Md5 == md5 ? "equal" : "different")}")
                    : (false, "not found"))
                && Step("get", () =>
                {
                    store.Get(key, back);
                    return (File.ReadAllBytes(back).AsSpan().SequenceEqual(bytes), "");
                })
                && Step("list", () => (store.List("backups/check-").Any(o => o.Key == key), ""));
            if (!passed) return 2;
            step = "delete";
            var timer = Stopwatch.StartNew();
            if (store.Delete(key))
            {
                error.WriteLine("WARNING: delete accepted: the bucket has no lock rule, a key can delete backups");
                return 2;
            }
            output.WriteLine($"delete: refused (the bucket lock is active), {timer.ElapsedMilliseconds} ms");
            output.WriteLine("backups-check: ok; the probe object stays in the bucket until the lifecycle rule expires it");
            return 0;
        }
        catch (R2Exception e)
        {
            error.WriteLine($"{step}: FAILED: {e.Message}");
            return 2;
        }
        finally
        {
            dir.Delete(recursive: true);
        }

        // runs one step and prints its time; false: it ran but the answer was wrong
        bool Step(string label, Func<(bool Ok, string Note)> run)
        {
            step = label;
            var timer = Stopwatch.StartNew();
            var (ok, note) = run();
            if (ok) output.WriteLine($"{label}: ok, {timer.ElapsedMilliseconds} ms{(note.Length > 0 ? ", " + note : "")}");
            else error.WriteLine($"{label}: FAILED{(note.Length > 0 ? ": " + note : "")}");
            return ok;
        }
    }
}
