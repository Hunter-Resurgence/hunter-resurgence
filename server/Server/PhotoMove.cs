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

    enum Verdict { Same, Superseded, Missing, Different, Gone }

    sealed class Counts
    {
        public long Files, Bytes, Same, SameBytes, Superseded, SupersededBytes, Missing, MissingBytes, Different, Extra, ExtraBytes, Gone, Refused;

        public void Add(Counts c)
        {
            Files += c.Files; Bytes += c.Bytes; Same += c.Same; SameBytes += c.SameBytes; Superseded += c.Superseded; SupersededBytes += c.SupersededBytes; Missing += c.Missing; MissingBytes += c.MissingBytes;
            Different += c.Different; Extra += c.Extra; ExtraBytes += c.ExtraBytes; Gone += c.Gone; Refused += c.Refused;
        }
    }

    sealed class Mover(PhotoMoveOptions o, DiskPhotoStore local, string localRoot, IPhotoStore bucket, TextWriter output, TextWriter error, int parallelism)
    {
        const int ProblemsShown = 20, ProgressEvery = 1000;
        readonly Counts total = new();
        readonly Sample problems = new(), notes = new();
        long downloads, copied, copiedBytes, alreadyThere, vanished, lateProblems, lateSuperseded, deleted, deletedBytes, supersededDeleted, changed, folders, pulled, pulledBytes;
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
                error.WriteLine($"photos-move: stopped at the first error, nothing more was done: {e.GetType().Name}: {e.Message}");
                Summary();
                return 2;
            }
            Summary();
            // a copy that finished leaves no "missing"; a dry run, a pull or a verify of a bucket that lacks pictures is not a failure unless it is the question (verify, delete) being asked
            var bad = total.Different + lateProblems > 0 || ((o.Verify || o.DeleteLocal) && total.Missing > 0);
            if (bad) error.WriteLine("photos-move: problems found (see above); exit 2");
            return bad ? 2 : 0;
        }

        // the ids to visit: the local folders and, unless only local files matter, the bucket's accounts
        IEnumerable<long> Accounts() =>
            o.Account is { } one ? [one] : local.Accounts().Union(o.DeleteLocal ? Enumerable.Empty<long>() : bucket.Accounts()).Order();

        void Line(string text) { lock (output) output.WriteLine(text); }

        void Problem(string text) => problems.Add(text);

        /// <summary>The first <see cref="ProblemsShown"/> lines of a kind, and how many there were.</summary>
        sealed class Sample
        {
            readonly List<string> lines = [];
            public long Count { get; private set; }
            public IReadOnlyList<string> Lines => lines;

            public void Add(string text)
            {
                lock (lines)
                {
                    if (lines.Count < ProblemsShown) lines.Add(text);
                    Count++;
                }
            }
        }

        static string Stamp(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        static string Versions(PhotoInfo l, PhotoInfo b) =>
            $"local {l.Length} bytes modified {Stamp(l.ModifiedUtc)}, bucket {b.Length} bytes modified {Stamp(b.ModifiedUtc)}{(l.Length == b.Length ? " (same size, other bytes)" : "")}";

        static string Hex(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));

        void Each<T>(IReadOnlyList<T> items, Action<T> body)
        {
            try { Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, body); }  // the first exception stops the scheduling of the rest
            catch (AggregateException e) { ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw(); }
        }

        /// <summary>The local file `l` against the bucket's `b` (null: not listed). Same only when the size and the bytes agree; a size that differs is decided without reading anything.
        /// Other content is Superseded when the bucket's object is newer than the local file (once the server writes to the bucket it never touches the folder, so the object is the current version) and Different when it is not.</summary>
        Verdict Compare(long account, PhotoInfo l, PhotoInfo? b)
        {
            if (b is null) return Verdict.Missing;
            if (b.Length != l.Length) return Differs(l, b);
            if (local.Read(account, l.Name) is not { } mine) return Verdict.Gone;
            if (mine.Length != b.Length) return Differs(l, b);
            if (b.Md5 is { } md5) return string.Equals(Hex(mine), md5, StringComparison.OrdinalIgnoreCase) ? Verdict.Same : Differs(l, b);
            Interlocked.Increment(ref downloads);  // the listing has no MD5 (the ETag is not one): compare the bytes themselves
            return bucket.Read(account, l.Name) is { } theirs ? (mine.AsSpan().SequenceEqual(theirs) ? Verdict.Same : Differs(l, b)) : Verdict.Missing;
        }

        static Verdict Differs(PhotoInfo l, PhotoInfo b) => b.ModifiedUtc > l.ModifiedUtc ? Verdict.Superseded : Verdict.Different;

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
            var deletable = new List<(PhotoInfo File, bool Superseded)>();
            for (var i = 0; i < names.Count; i++)
            {
                var p = names[i];
                mine.Files++; mine.Bytes += p.Length;
                switch (verdicts[i])
                {
                    case Verdict.Same: mine.Same++; mine.SameBytes += p.Length; deletable.Add((p, false)); break;
                    case Verdict.Superseded:
                        mine.Superseded++; mine.SupersededBytes += p.Length; deletable.Add((p, true));
                        notes.Add($"superseded: {id}/{p.Name}: {Versions(p, listed[p.Name])}: the bucket's object is newer");
                        break;
                    case Verdict.Missing: mine.Missing++; mine.MissingBytes += p.Length; missing.Add(p); break;
                    case Verdict.Gone: mine.Gone++; break;
                    default:
                        mine.Different++;
                        Problem($"different: {id}/{p.Name}: {Versions(p, listed[p.Name])}: left alone");
                        break;
                }
            }
            var localNames = names.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            var extra = listed.Values.Where(p => !localNames.Contains(p.Name)).ToList();
            mine.Extra = extra.Count; mine.ExtraBytes = extra.Sum(p => p.Length);
            if (o.Verify || o.DeleteLocal) foreach (var p in missing) Problem($"missing in the bucket: {id}/{p.Name}");

            if (o.Account is not null || (!o.Apply && !o.Verify))
                Line($"account {id}: local {mine.Files} files {mine.Bytes} bytes, in the bucket as is {mine.Same}, superseded in the bucket {mine.Superseded}, missing {mine.Missing}, different {mine.Different}, only in the bucket {mine.Extra}");

            if (o.Apply)
            {
                if (o.DeleteLocal) Delete(id, deletable);
                else if (o.Pull) Pull(id, extra);
                else Copy(id, missing);
            }
            total.Add(mine);
        }

        // reads gigabytes and pushes state.db out of the host's memory: on `write lock held` lines stop and go on at a quiet hour, it continues where it stopped
        void Copy(long id, List<PhotoInfo> missing) => Each(missing, l =>
        {
            if (local.Read(id, l.Name) is not { } bytes) { Interlocked.Increment(ref vanished); return; }  // taken away since the listing
            if (bucket.Write(id, l.Name, bytes, overwrite: false))
            {
                // the file went while the upload ran (an account delete, an erased picture): the upload is taken back, or the bucket would keep it (#1863). Only the bytes this run sent are deleted: the server may have written the name anew
                if (local.Stat(id, l.Name) is null && bucket.Read(id, l.Name) is { } sent && sent.AsSpan().SequenceEqual(bytes))
                {
                    bucket.Delete(id, l.Name);
                    Interlocked.Increment(ref vanished);
                    return;
                }
                Interlocked.Add(ref copiedBytes, bytes.Length);
                if (Interlocked.Increment(ref copied) is var n && n % ProgressEvery == 0) Progress("copied", n);
                return;
            }
            // the name appeared since the listing (the server, or another run): it is never overwritten, only compared
            var there = bucket.Stat(id, l.Name);
            switch (Compare(id, l, there))
            {
                case Verdict.Same: Interlocked.Increment(ref alreadyThere); break;
                case Verdict.Gone: Interlocked.Increment(ref vanished); break;  // the local file went meanwhile
                case Verdict.Missing:  // it was there when the write was refused and is not now: nothing was overwritten, the next run copies it
                    Interlocked.Increment(ref lateProblems);
                    Problem($"not copied: {id}/{l.Name}: the bucket's object appeared and was gone again: run again");
                    break;
                case Verdict.Superseded:
                    Interlocked.Increment(ref lateSuperseded);
                    notes.Add($"superseded: {id}/{l.Name}: {Versions(l, there!)}: the bucket's object is newer");
                    break;
                default:
                    Interlocked.Increment(ref lateProblems);
                    Problem($"different: {id}/{l.Name}: {Versions(l, there!)}: left alone");
                    break;
            }
        });

        /// <summary>Removes a local file only when this run's listing of the bucket, taken just before, has an object of the same name with the same size and MD5 (or bytes), or a newer object with other content (superseded), and the file is still the one that was compared.
        /// Run it only after at least a day of live traffic on the bucket with a clean log, right after a fresh --verify.
        /// Stops at the first error. ponytail: a file replaced between the compare and the delete with the same size and modification time would go; the server does not write the local folder once the bucket is on.</summary>
        void Delete(long id, List<(PhotoInfo File, bool Superseded)> verified)
        {
            foreach (var (l, superseded) in verified)
            {
                if (local.Stat(id, l.Name) is not { } now) { vanished++; continue; }
                if (now.Length != l.Length || now.ModifiedUtc != l.ModifiedUtc) { changed++; continue; }
                if (!local.Delete(id, l.Name)) { vanished++; continue; }
                deleted++; deletedBytes += l.Length;
                if (superseded) supersededDeleted++;
                if (deleted % ProgressEvery == 0) Progress("deleted", deleted);
            }
            // only an empty folder goes: a file that came meanwhile (or a temporary one) keeps it
            try { Directory.Delete(Path.Combine(localRoot, id.ToString(CultureInfo.InvariantCulture)), recursive: false); folders++; }
            catch (Exception e) when (e is IOException or DirectoryNotFoundException or UnauthorizedAccessException) { }
        }

        /// <summary>Objects that are in the bucket and not on the disk come back, never over a local file; the bytes must match the listing's size and MD5 when it has one.
        /// So a picture changed while on the bucket comes back in its older local version (the dry run's `superseded`).</summary>
        void Pull(long id, List<PhotoInfo> extra) => Each(extra, b =>
        {
            if (bucket.Read(id, b.Name) is not { } bytes || bytes.Length != b.Length || (b.Md5 is { } md5 && !string.Equals(Hex(bytes), md5, StringComparison.OrdinalIgnoreCase)))
            {
                Interlocked.Increment(ref lateProblems);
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
            Line($"  superseded in the bucket (other content, the bucket's object is newer): {t.Superseded} files {t.SupersededBytes} bytes");
            Line($"  missing in the bucket: {t.Missing} files {t.MissingBytes} bytes");
            Line($"  different in the bucket (never overwritten): {t.Different}");
            Line($"  only in the bucket: {t.Extra} files {t.ExtraBytes} bytes");
            if (t.Gone > 0) Line($"  taken away while the run read them: {t.Gone}");
            if (t.Refused > 0) Line($"  local names the store refuses (not touched): {t.Refused}");
            if (downloads > 0) Line($"the bucket's listing has no MD5 (its ETag is not one): {downloads} files were compared by downloading the object");
            var seconds = clock.Elapsed.TotalSeconds;
            if (o.Verify)
                Line($"verify: ok {t.Same}, superseded {t.Superseded}, missing {t.Missing}, different {t.Different}, only in the bucket {t.Extra}");
            else if (o.DeleteLocal && !o.Apply)
                Line($"would delete: {t.Same + t.Superseded} files {t.SameBytes + t.SupersededBytes} bytes (of them superseded: {t.Superseded}); kept, not verified: {t.Files - t.Same - t.Superseded - t.Gone}");
            else if (o.DeleteLocal)
            {
                Line($"deleted: {deleted} files {deletedBytes} bytes (of them superseded: {supersededDeleted}) in {seconds:F1} s; kept, not verified: {t.Files - t.Same - t.Superseded - t.Gone}; changed or gone meanwhile: {changed + vanished}; empty folders removed: {folders}");
                try
                {
                    var (files, bytes) = Remaining();
                    Line($"the local folder still holds {files} files {bytes} bytes");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Line($"the local folder could not be measured: {e.Message}");
                }
            }
            else if (o.Pull && !o.Apply)
                Line($"would pull: {t.Extra} files {t.ExtraBytes} bytes");
            else if (o.Pull)
                Line($"pulled: {pulled} files {pulledBytes} bytes in {seconds:F1} s");
            else if (!o.Apply)
                Line($"would copy: {t.Missing} files {t.MissingBytes} bytes");
            else
                Line($"copied: {copied} files {copiedBytes} bytes in {seconds:F1} s ({copied / Math.Max(seconds, 0.001):F0} files/s, {copiedBytes / Math.Max(seconds, 0.001) / 1e6:F1} MB/s); already there: {alreadyThere}; taken away meanwhile: {vanished}");
            if (lateProblems > 0) Line($"  different or unreadable when the run reached them: {lateProblems}");
            if (lateSuperseded > 0) Line($"  superseded when the run reached them: {lateSuperseded}");
            Show("superseded", notes);
            Show("problems", problems);
        }

        void Show(string what, Sample sample)
        {
            if (sample.Count == 0) return;
            Line($"{what}: {sample.Count} (first {sample.Lines.Count}):");
            foreach (var p in sample.Lines) Line($"  {p}");
        }

        // Only what the disk store lists: *.tmp, *.part, folders that are no account and loose files are not counted, so 0 left is no proof that the folder is empty.
        (long Files, long Bytes) Remaining()
        {
            long files = 0, bytes = 0;
            foreach (var id in local.Accounts().Where(id => o.Account is null || id == o.Account))
                foreach (var p in local.List(id)) { files++; bytes += p.Length; }
            return (files, bytes);
        }
    }
}
