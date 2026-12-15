using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace Resurgence.Server;

/// <summary>What `admin photos-move` was asked: `Apply` writes (without it every mode only reports); at most one of `Verify`, `DeleteLocal`, `Pull`; none of them is the copy to the bucket.</summary>
public sealed record PhotoMoveOptions(bool Apply, bool Verify, bool DeleteLocal, bool Pull, long? Account);

/// <summary>`admin photos-move` (#1851): the pictures of the local folder `photos/` into the bucket, proven identical, then removed from the disk. The local folder is read directly and the bucket as given
/// (never through the fallback store: it must see what is really in the bucket). Every file is compared by size and MD5: the bucket's listing gives the MD5 when its ETag is one (a single PUT's is), else the
/// object is downloaded and the bytes compared. Nothing here ever overwrites a bucket object or deletes one.</summary>
public static class PhotoMove
{
    /// <summary>Null: not a usage this command has.</summary>
    public static PhotoMoveOptions? Parse(string[] args)
    {
        bool apply = false, verify = false, delete = false, pull = false;
        long? account = null;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--apply": apply = true; break;
                case "--verify": verify = true; break;
                case "--delete-local": delete = true; break;
                case "--pull": pull = true; break;
                case "--account" when i + 1 < args.Length && long.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var id): account = id; i++; break;
                default: return null;
            }
        return (verify ? 1 : 0) + (delete ? 1 : 0) + (pull ? 1 : 0) > 1 || (verify && apply) ? null : new PhotoMoveOptions(apply, verify, delete, pull, account);
    }

    /// <summary>0 done; 2 a copy, verification or listing problem (the first line of `error` says which). The caller has checked the usage and the settings (exit 1).</summary>
    public static int Run(PhotoMoveOptions options, string localRoot, IPhotoStore bucket, TextWriter output, TextWriter error, int parallelism = 8) =>
        new Mover(options, new DiskPhotoStore(localRoot), localRoot, bucket, output, error, parallelism).Run();

    enum Verdict { Same, Missing, Different, Gone }

    sealed class Counts
    {
        public long Files, Bytes, Same, SameBytes, Missing, MissingBytes, Different, Extra, ExtraBytes, Gone, Refused;

        public void Add(Counts c)
        {
            Files += c.Files; Bytes += c.Bytes; Same += c.Same; SameBytes += c.SameBytes; Missing += c.Missing; MissingBytes += c.MissingBytes;
            Different += c.Different; Extra += c.Extra; ExtraBytes += c.ExtraBytes; Gone += c.Gone; Refused += c.Refused;
        }
    }

    sealed class Mover(PhotoMoveOptions o, DiskPhotoStore local, string localRoot, IPhotoStore bucket, TextWriter output, TextWriter error, int parallelism)
    {
        const int ProblemsShown = 20, ProgressEvery = 1000;
        readonly Counts total = new();
        readonly List<string> problems = [];
        long problemCount, downloads, copied, copiedBytes, alreadyThere, vanished, lateDifferent, deleted, deletedBytes, changed, kept, folders, pulled, pulledBytes;
        readonly Stopwatch clock = Stopwatch.StartNew();

        public int Run()
        {
            Line($"photos-move: {(o.Verify ? "verify" : o.DeleteLocal ? "delete-local" : o.Pull ? "pull" : "copy")}, {(o.Apply ? "apply" : o.Verify ? "read only" : "dry run, nothing is written (add --apply)")}, {(o.Account is { } a ? $"account {a}" : "every account")}");
            try
            {
                foreach (var account in Accounts())
                    DoAccount(account);
            }
            catch (Exception e)
            {
                Summary();
                error.WriteLine($"photos-move: stopped at the first error, nothing more was done: {e.GetType().Name}: {e.Message}");
                return 2;
            }
            Summary();
            // a copy that finished leaves no "missing"; a dry run, a pull or a verify of a bucket that lacks pictures is not a failure unless it is the question (verify, delete) being asked
            var bad = total.Different + lateDifferent > 0 || ((o.Verify || o.DeleteLocal) && total.Missing > 0);
            if (bad) error.WriteLine("photos-move: problems found (see above); exit 2");
            return bad ? 2 : 0;
        }

        // the ids to visit: the local folders and, unless only local files matter, the bucket's accounts
        IEnumerable<long> Accounts() =>
            o.Account is { } one ? [one] : local.Accounts().Union(o.DeleteLocal ? Enumerable.Empty<long>() : bucket.Accounts()).Order();

        void Line(string text) { lock (output) output.WriteLine(text); }

        void Problem(string text)
        {
            lock (problems)
            {
                if (problems.Count < ProblemsShown) problems.Add(text);
                problemCount++;
            }
        }

        static string Hex(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));

        void Each<T>(IReadOnlyList<T> items, Action<T> body)
        {
            try { Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, body); }  // the first exception stops the scheduling of the rest
            catch (AggregateException e) { ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw(); }
        }

        /// <summary>The local file `l` against the bucket's `b` (null: not listed). Same only when the size and the bytes agree; a size that differs is decided without reading anything.</summary>
        Verdict Compare(long account, PhotoInfo l, PhotoInfo? b)
        {
            if (b is null) return Verdict.Missing;
            if (b.Length != l.Length) return Verdict.Different;
            if (local.Read(account, l.Name) is not { } mine) return Verdict.Gone;
            if (mine.Length != b.Length) return Verdict.Different;
            if (b.Md5 is { } md5) return string.Equals(Hex(mine), md5, StringComparison.OrdinalIgnoreCase) ? Verdict.Same : Verdict.Different;
            Interlocked.Increment(ref downloads);  // the listing has no MD5 (the ETag is not one): compare the bytes themselves
            return bucket.Read(account, l.Name) is { } theirs ? (mine.AsSpan().SequenceEqual(theirs) ? Verdict.Same : Verdict.Different) : Verdict.Missing;
        }

        void DoAccount(long id)
        {
            // a failing listing throws before anything of this account is touched
            var files = local.List(id);
            var listed = bucket.List(id).ToDictionary(p => p.Name, StringComparer.Ordinal);
            var mine = new Counts();
            var names = files.Where(p => PhotoStores.ValidName(p.Name)).ToList();
            mine.Refused = files.Count - names.Count;
            var verdicts = new Verdict[names.Count];
            Each(Enumerable.Range(0, names.Count).ToList(), i => verdicts[i] = Compare(id, names[i], listed.GetValueOrDefault(names[i].Name)));

            var missing = new List<PhotoInfo>();
            var same = new List<PhotoInfo>();
            for (var i = 0; i < names.Count; i++)
            {
                var p = names[i];
                mine.Files++; mine.Bytes += p.Length;
                switch (verdicts[i])
                {
                    case Verdict.Same: mine.Same++; mine.SameBytes += p.Length; same.Add(p); break;
                    case Verdict.Missing: mine.Missing++; mine.MissingBytes += p.Length; missing.Add(p); break;
                    case Verdict.Gone: mine.Gone++; break;
                    default:
                        mine.Different++;
                        Problem($"different: {id}/{p.Name}: local {p.Length} bytes, bucket {listed[p.Name].Length} bytes{(p.Length == listed[p.Name].Length ? " (same size, other bytes)" : "")}: left alone");
                        break;
                }
            }
            var localNames = names.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            var extra = listed.Values.Where(p => !localNames.Contains(p.Name)).ToList();
            mine.Extra = extra.Count; mine.ExtraBytes = extra.Sum(p => p.Length);
            if (o.Verify || o.DeleteLocal) foreach (var p in missing) Problem($"missing in the bucket: {id}/{p.Name}");

            if (o.Account is not null || (!o.Apply && !o.Verify))
                Line($"account {id}: local {mine.Files} files {mine.Bytes} bytes, in the bucket as is {mine.Same}, missing {mine.Missing}, different {mine.Different}, only in the bucket {mine.Extra}");

            if (o.Apply)
            {
                if (o.DeleteLocal) Delete(id, same);
                else if (o.Pull) Pull(id, extra);
                else Copy(id, missing);
            }
            total.Add(mine);
        }

        void Copy(long id, List<PhotoInfo> missing) => Each(missing, l =>
        {
            if (local.Read(id, l.Name) is not { } bytes) { Interlocked.Increment(ref vanished); return; }  // taken away since the listing
            if (bucket.Write(id, l.Name, bytes, overwrite: false))
            {
                Interlocked.Add(ref copiedBytes, bytes.Length);
                if (Interlocked.Increment(ref copied) is var n && n % ProgressEvery == 0) Progress("copied", n);
                return;
            }
            // the name appeared since the listing (the server, or another run): it is never overwritten, only compared
            if (Compare(id, l, bucket.Stat(id, l.Name)) == Verdict.Same) Interlocked.Increment(ref alreadyThere);
            else { Interlocked.Increment(ref lateDifferent); Problem($"different: {id}/{l.Name}: the bucket has another object under this name: left alone"); }
        });

        /// <summary>Removes a local file only when this run's listing of the bucket, taken just before, has an object of the same name with the same size and MD5 (or bytes), and the file is still the one that was compared.
        /// Stops at the first error. ponytail: a file replaced between the compare and the delete with the same size and modification time would go; the server does not write the local folder once the bucket is on.</summary>
        void Delete(long id, List<PhotoInfo> verified)
        {
            foreach (var l in verified)
            {
                if (local.Stat(id, l.Name) is not { } now) { vanished++; continue; }
                if (now.Length != l.Length || now.ModifiedUtc != l.ModifiedUtc) { changed++; continue; }
                if (local.Delete(id, l.Name)) { deleted++; deletedBytes += l.Length; }
                if (deleted % ProgressEvery == 0 && deleted > 0) Progress("deleted", deleted);
            }
            // only an empty folder goes: a file that came meanwhile (or a temporary one) keeps it
            try { Directory.Delete(Path.Combine(localRoot, id.ToString(CultureInfo.InvariantCulture)), recursive: false); folders++; }
            catch (Exception e) when (e is IOException or DirectoryNotFoundException or UnauthorizedAccessException) { }
        }

        /// <summary>Objects that are in the bucket and not on the disk come back, never over a local file; the bytes must match the listing's size and MD5 when it has one.</summary>
        void Pull(long id, List<PhotoInfo> extra) => Each(extra, b =>
        {
            if (bucket.Read(id, b.Name) is not { } bytes || bytes.Length != b.Length || (b.Md5 is { } md5 && !string.Equals(Hex(bytes), md5, StringComparison.OrdinalIgnoreCase)))
            {
                Interlocked.Increment(ref lateDifferent);
                Problem($"not pulled: {id}/{b.Name}: the object is gone or does not match its listing");
                return;
            }
            if (!local.Write(id, b.Name, bytes, overwrite: false)) return;  // a local file appeared: kept
            Interlocked.Add(ref pulledBytes, bytes.Length);
            if (Interlocked.Increment(ref pulled) is var n && n % ProgressEvery == 0) Progress("pulled", n);
        });

        // `n` is the count that reached the threshold; the bytes are read a moment later, with uploads still running
        void Progress(string what, long n)
        {
            var seconds = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            var bytes = what switch { "copied" => Volatile.Read(ref copiedBytes), "pulled" => Volatile.Read(ref pulledBytes), _ => deletedBytes };
            Line($"progress: {what} {n} files, {bytes} bytes, {n / seconds:F0} files/s, {bytes / seconds / 1e6:F1} MB/s");
        }

        void Summary()
        {
            var t = total;
            Line($"total: local {t.Files} files {t.Bytes} bytes");
            Line($"  in the bucket with the same size and MD5: {t.Same} files {t.SameBytes} bytes");
            Line($"  missing in the bucket: {t.Missing} files {t.MissingBytes} bytes");
            Line($"  different in the bucket (never overwritten): {t.Different}");
            Line($"  only in the bucket: {t.Extra} files {t.ExtraBytes} bytes");
            if (t.Gone > 0) Line($"  taken away while the run read them: {t.Gone}");
            if (t.Refused > 0) Line($"  local names the store refuses (not touched): {t.Refused}");
            if (downloads > 0) Line($"the bucket's listing has no MD5 (its ETag is not one): {downloads} files were compared by downloading the object");
            var seconds = clock.Elapsed.TotalSeconds;
            if (o.Verify)
                Line($"verify: ok {t.Same}, missing {t.Missing}, different {t.Different}, only in the bucket {t.Extra}");
            else if (o.DeleteLocal && !o.Apply)
                Line($"would delete: {t.Same} files {t.SameBytes} bytes; kept, not verified: {t.Files - t.Same - t.Gone}");
            else if (o.DeleteLocal)
            {
                Line($"deleted: {deleted} files {deletedBytes} bytes in {seconds:F1} s; kept, not verified: {t.Files - t.Same - t.Gone}; changed or gone meanwhile: {changed + vanished}; empty folders removed: {folders}");
                var (files, bytes) = Remaining();
                Line($"the local folder still holds {files} files {bytes} bytes");
            }
            else if (o.Pull && !o.Apply)
                Line($"would pull: {t.Extra} files {t.ExtraBytes} bytes");
            else if (o.Pull)
                Line($"pulled: {pulled} files {pulledBytes} bytes in {seconds:F1} s");
            else if (!o.Apply)
                Line($"would copy: {t.Missing} files {t.MissingBytes} bytes");
            else
                Line($"copied: {copied} files {copiedBytes} bytes in {seconds:F1} s ({copied / Math.Max(seconds, 0.001):F0} files/s, {copiedBytes / Math.Max(seconds, 0.001) / 1e6:F1} MB/s); already there: {alreadyThere}; taken away meanwhile: {vanished}");
            if (lateDifferent > 0) Line($"  different or unreadable when the run reached them: {lateDifferent}");
            if (problemCount > 0)
            {
                Line($"problems: {problemCount} (first {Math.Min(problemCount, ProblemsShown)}):");
                foreach (var p in problems) Line($"  {p}");
            }
        }

        (long Files, long Bytes) Remaining()
        {
            long files = 0, bytes = 0;
            foreach (var id in local.Accounts().Where(id => o.Account is null || id == o.Account))
                foreach (var p in local.List(id)) { files++; bytes += p.Length; }
            return (files, bytes);
        }
    }
}
