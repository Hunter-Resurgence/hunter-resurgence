using System.Diagnostics;
using System.Security.Cryptography;

namespace Resurgence.Server;

/// <summary>`admin photos-check`: the keys of the `photo_store` block against the bucket itself (not the folder behind it): put, stat, read, list, the accounts listing, a write-once write of the same name (must say it exists), delete, and
/// the DeleteObjects an account's deletion uses, on probe objects `photos/0/check-&lt;random&gt;.jpg` and `-b.jpg`. A probe is removed even after a failure. Exit code 0 when every step passed, or when there is no block.</summary>
public static class PhotoCheck
{
    public static int Run(R2Config? config, TextWriter output, TextWriter error, R2PhotoStore? store = null)
    {
        if (config is null)
        {
            output.WriteLine("photos-check: settings.json has no photo_store block: the pictures are on the local disk, nothing to check");
            return 0;
        }
        store ??= new R2PhotoStore(config);
        output.WriteLine($"photos-check: {config.Endpoint.Host}, bucket {config.Bucket}");
        const long Account = 0;
        var name = $"check-{Guid.NewGuid():N}.jpg";
        var second = name.Replace(".jpg", "-b.jpg", StringComparison.Ordinal);
        var bytes = RandomNumberGenerator.GetBytes(256);
        var step = "";
        var ok = false;
        try
        {
            ok = Step("put", () => (store.Write(Account, name, bytes), ""))
                && Step("stat", () => store.Stat(Account, name) is { } info ? (info.Length == bytes.Length, $"{info.Length} bytes, etag is the MD5: {(info.Md5 == Convert.ToHexStringLower(MD5.HashData(bytes)) ? "yes" : "no")}") : (false, "not found"))
                && Step("read", () => store.Read(Account, name) is { } back ? (back.AsSpan().SequenceEqual(bytes), "") : (false, "not found"))
                && Step("list", () => (store.List(Account, name).Any(p => p.Name == name), ""))
                && Step("accounts", () => (store.Accounts().Contains(Account), ""))
                && Step("write-once", () => store.Write(Account, name, bytes, overwrite: false) ? (false, "overwrote an existing object") : (true, "the second write was refused, as it must"))
                && Step("delete", () => (store.Delete(Account, name), ""))
                // every account deletion sends this request: while it fails, deletions fail or leave pictures behind, though every other step passes
                && Step("delete-many", () =>
                {
                    store.Write(Account, second, bytes);
                    store.DeleteKeys([R2PhotoStore.KeyOf(Account, second)]);  // the request an account's deletion sends
                    return store.Stat(Account, second) is null ? (true, "") : (false, "still there");
                });
        }
        catch (R2Exception e)
        {
            error.WriteLine($"photos-check: {step} failed: {e.Message}");
        }
        finally
        {
            if (!ok)  // whatever stopped the check, the probes are removed
                foreach (var probe in new[] { name, second })
                    try { if (store.Delete(Account, probe)) output.WriteLine("the probe object was removed"); }
                    catch (Exception e)
                    {
                        error.WriteLine($"photos-check: the probe object could not be removed ({(e is R2Exception ? e.Message : e.GetType().Name)}): remove photos/0/{probe} by hand");
                    }
        }
        if (ok) output.WriteLine("photos-check: ok");
        return ok ? 0 : 1;

        // runs one step and prints its time and note; false: it ran but the answer was wrong
        bool Step(string label, Func<(bool Ok, string Note)> run)
        {
            step = label;
            var timer = Stopwatch.StartNew();
            var (passed, note) = run();
            if (passed) output.WriteLine($"{label}: ok, {timer.ElapsedMilliseconds} ms{(note.Length > 0 ? ", " + note : "")}");
            else error.WriteLine($"photos-check: {label} failed{(note.Length > 0 ? ": " + note : "")}");
            return passed;
        }
    }
}
