using System.Diagnostics;
using System.Security.Cryptography;

namespace Resurgence.Server;

/// <summary>`admin photos-check`: the keys of the `photo_store` block against the bucket itself (not the folder behind it): put, stat, read, list, a write-once write of the same name (must say it exists) and delete of a probe object `photos/0/check-&lt;random&gt;.jpg`.
/// The probe is removed even after a failure. Exit code 0 when every step passed, or when there is no block.</summary>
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
        var bytes = RandomNumberGenerator.GetBytes(256);
        var step = "";
        var ok = false;
        try
        {
            ok = Step("put", () => (store.Write(Account, name, bytes), ""))
                && Step("stat", () => store.Stat(Account, name) is { } info ? (info.Length == bytes.Length, $"{info.Length} bytes, etag is the MD5: {(info.Md5 == Convert.ToHexStringLower(MD5.HashData(bytes)) ? "yes" : "no")}") : (false, "not found"))
                && Step("read", () => store.Read(Account, name) is { } back ? (back.AsSpan().SequenceEqual(bytes), "") : (false, "not found"))
                && Step("list", () => (store.List(Account, name).Any(p => p.Name == name), ""))
                && Step("write-once", () => store.Write(Account, name, bytes, overwrite: false) ? (false, "overwrote an existing object") : (true, "the second write was refused, as it must"))
                && Step("delete", () => (store.Delete(Account, name), ""));
        }
        catch (R2Exception e)
        {
            error.WriteLine($"photos-check: {step} failed: {e.Message}");
        }
        if (!ok)
        {
            try { if (store.Delete(Account, name)) output.WriteLine("the probe object was removed"); }
            catch (R2Exception e) { error.WriteLine($"photos-check: the probe object could not be removed ({e.Message}): remove photos/0/{name} by hand"); }
        }
        else output.WriteLine("photos-check: ok");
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
