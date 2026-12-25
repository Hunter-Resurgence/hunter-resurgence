using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The content packages: a launcher keeps its folder equal to the list the operator signed, and any failure leaves the folder as it was.</summary>
public sealed partial class ContentPackagesTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory().FullName;
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly LogLines log = new();
    readonly Server server = new();

    string Folder => Path.Combine(dir, "content");
    string Staging => Folder + ".new";
    string[] Retired() => Directory.GetDirectories(dir, "content.old-*");

    readonly List<string> readOnly = [];

    public void Dispose()
    {
        foreach (var f in readOnly.Where(File.Exists)) File.SetAttributes(f, FileAttributes.Normal);
        DropLinks(new DirectoryInfo(dir));
        Directory.Delete(dir, true);
        key.Dispose();
    }

    /// <summary>A junction is removed as a link first: a recursive delete must not go through it.</summary>
    static void DropLinks(DirectoryInfo folder)
    {
        foreach (var d in folder.EnumerateDirectories())
            if (d.LinkTarget is not null) d.Delete(); else DropLinks(d);
    }

    string ReadOnly(string file)
    {
        File.SetAttributes(file, FileAttributes.ReadOnly);
        readOnly.Add(file);
        return file;
    }

    /// <summary>A server by path; a path it does not know is 404. <c>Status</c> answers a path with an error, <c>Hang</c> never answers it, <c>StallAfter</c> sends a file up to that byte and then nothing more, <c>Drip</c> sends it in pieces with a wait before each; a file is served with Range as a real server does unless <c>IgnoreRange</c>.</summary>
    sealed class Server : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Bodies { get; } = [];
        public Dictionary<string, HttpStatusCode> Status { get; } = [];
        public HashSet<string> Hang { get; } = [];
        public Dictionary<string, int> StallAfter { get; } = [];
        public Dictionary<string, (int Piece, TimeSpan Wait)> Drip { get; } = [];
        public bool IgnoreRange { get; set; }
        /// <summary>Every request with a Range is answered with this.</summary>
        public HttpStatusCode? RangeStatus { get; set; }
        /// <summary>A file answer ends at that byte, cleanly and without a length.</summary>
        public Dictionary<string, int> Cut { get; } = [];
        /// <summary>Added to the first byte a partial answer says it starts at: a proxy that answers another range.</summary>
        public int RangeShift { get; set; }
        /// <summary>The Last-Modified of the file answers; an If-Range of another time gets the whole file.</summary>
        public DateTimeOffset? Modified { get; set; }
        public List<string> Asked { get; } = [];
        public List<string?> Ranges { get; } = [];
        public List<string?> Cookies { get; } = [];
        /// <summary>The body of the answers of <see cref="Status"/>.</summary>
        public string ErrorBody { get; set; } = "";
        /// <summary>Called with the path of each request, before it is answered.</summary>
        public Action<string>? OnAsk { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Asked.Add(path);
            try { OnAsk?.Invoke(path); }
            finally
            {
                Ranges.Add(request.Headers.Range?.ToString());  // also when it throws: the lists stay in step
                Cookies.Add(request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join("; ", cookies) : null);
            }
            if (Hang.Contains(path)) await Task.Delay(Timeout.Infinite, ct);
            if (Status.TryGetValue(path, out var status)) return new HttpResponseMessage(status) { Content = new StringContent(ErrorBody) };
            if (!Bodies.TryGetValue(path, out var body)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (RangeStatus is { } refusal && request.Headers.Range is not null) return new HttpResponseMessage(refusal);
            var range = IgnoreRange || (request.Headers.IfRange?.Date is { } unchangedSince && Modified > unchangedSince) ? null : request.Headers.Range?.Ranges.First();
            var from = (int)(range?.From ?? 0);
            var until = range?.To is { } to ? (int)to + 1 : body.Length;
            var sent = body[from..until];
            var partial = from > 0 || range?.To is not null;
            HttpContent content = StallAfter.TryGetValue(path, out var stall) && stall < until
                ? new StreamContent(new Slow(sent[..Math.Max(stall - from, 0)], hang: true))
                : Cut.TryGetValue(path, out var cut) && cut < until ? new StreamContent(new Slow(sent[..Math.Max(cut - from, 0)]))
                : Drip.TryGetValue(path, out var drip) ? new StreamContent(new Slow(sent, drip.Piece, drip.Wait)) : new ByteArrayContent(sent);
            var answer = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = content };
            if (partial) answer.Content.Headers.ContentRange = new(from + RangeShift, from + RangeShift + sent.Length - 1, body.Length);
            answer.Content.Headers.LastModified = Modified;
            return answer;
        }
    }

    /// <summary>Gives its bytes in pieces of at most <paramref name="piece"/>, each after <paramref name="wait"/>; with <paramref name="hang"/> it then waits until cancelled.</summary>
    sealed class Slow(byte[] bytes, int piece = int.MaxValue, TimeSpan wait = default, bool hang = false) : Stream
    {
        int at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (at < bytes.Length)
            {
                await Task.Delay(wait, ct);
                var n = Math.Min(Math.Min(buffer.Length, piece), bytes.Length - at);
                bytes.AsMemory(at, n).CopyTo(buffer);
                at += n;
                return n;
            }
            if (hang) await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    ContentPackages Packages(TimeSpan? stall = null, string? folder = null) => new(folder ?? Folder, ECDsa.Create(key.ExportParameters(false)), new HttpClient(server) { BaseAddress = new Uri("https://server.test") }, log, stall);

    static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>Publishes a list of one package whose files are these (name, content), signed with <paramref name="signer"/> (default: the launcher's key); a file's served body is <c>served</c> when it names one.</summary>
    void Publish(Dictionary<string, byte[]> files, ECDsa? signer = null, Dictionary<string, byte[]>? served = null)
    {
        var entries = string.Join(",", files.Select(f => $$"""{"name":"{{f.Key}}","size":{{f.Value.Length}},"sha256":"{{Sha(f.Value)}}"}"""));
        PublishList(Encoding.UTF8.GetBytes($$"""{"packages":[{"name":"pack","version":2,"files":[{{entries}}]}]}"""), signer);
        foreach (var (name, body) in served ?? files) server.Bodies["/content/files/" + name] = body;
    }

    void PublishList(byte[] list, ECDsa? signer = null)
    {
        server.Bodies["/content/list"] = list;
        server.Bodies["/content/list.sig"] = (signer ?? key).SignData(list, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    void Old(string name, string text) => OldBytes(name, Encoding.UTF8.GetBytes(text));

    void OldBytes(string name, byte[] bytes)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(Path.Combine(Folder, name), bytes);
    }

    static string[] NamesIn(string folder) => Directory.Exists(folder) ? [.. Directory.GetFiles(folder).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal)] : [];
    string[] Names() => NamesIn(Folder);
    string[] Staged() => NamesIn(Staging);
    string Text(string name) => File.ReadAllText(Path.Combine(Folder, name));

    static byte[] Bytes(int length) { var b = new byte[length]; new Random(7).NextBytes(b); return b; }

    [Fact]
    public async Task ASignedListIsDownloadedCheckedAndTheOtherFilesAreRemoved()
    {
        Old("pack_v1.arc", "old"); Old("pack_v1.tab", "old"); Old("stray.part", "x"); Old("same.arc", "kept");
        Publish(new() { ["pack_v2.arc"] = [1, 2, 3], ["pack_v2.tab"] = [4, 5], ["same.arc"] = Encoding.UTF8.GetBytes("kept") });

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v2.arc", "pack_v2.tab", "same.arc"], Names());
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
        Assert.DoesNotContain("/content/files/same.arc", server.Asked);  // a file that already matches is not downloaded again
    }

    [Fact]
    public async Task SubfoldersAreRemovedTooBecauseTheGameReadsArchivesAtAnyDepth()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "sub", "deeper"));
        File.WriteAllText(Path.Combine(Folder, "sub", "deeper", "player.arc"), "not listed");
        Publish(new() { ["pack_v1.arc"] = [1] });

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Empty(Directory.GetDirectories(Folder));
    }

    [Fact]
    public async Task ReadOnlyFilesAndFoldersAreRemovedToo()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "sub"));
        var inner = Path.Combine(Folder, "sub", "player.arc");
        File.WriteAllText(inner, "x");
        File.SetAttributes(inner, FileAttributes.ReadOnly);
        Old("old.arc", "x");
        File.SetAttributes(Path.Combine(Folder, "old.arc"), FileAttributes.ReadOnly);
        Publish(new() { ["pack_v1.arc"] = [1] });

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Empty(Directory.GetDirectories(Folder));
    }

    static bool Junction(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        p!.WaitForExit();
        return Directory.Exists(link);
    }

    // a junction or a symbolic link in the folder is removed as a link: its target, outside the folder, is not touched (not even its read-only flag)
    [Fact]
    public async Task LinksInTheFolderAreRemovedAsLinksAndTheirTargetsAreNeverTouched()
    {
        var outside = Path.Combine(dir, "outside");
        Directory.CreateDirectory(outside);
        var inTarget = Path.Combine(outside, "private.arc");
        File.WriteAllText(inTarget, "private");
        ReadOnly(inTarget);
        var fileTarget = Path.Combine(dir, "private-file.arc");
        File.WriteAllText(fileTarget, "private");
        ReadOnly(fileTarget);
        Directory.CreateDirectory(Path.Combine(Folder, "sub"));
        Assert.SkipUnless(Junction(Path.Combine(Folder, "junction"), outside) && Junction(Path.Combine(Folder, "sub", "inner"), outside), "this PC refuses to make a junction");
        var symlink = false;
        try { File.CreateSymbolicLink(Path.Combine(Folder, "link.arc"), fileTarget); symlink = true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }  // no symbolic link for this user: the junctions are still proven
        Publish(new() { ["pack_v1.arc"] = [1] });

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Empty(Directory.GetDirectories(Folder));
        Assert.False(symlink && File.Exists(Path.Combine(Folder, "link.arc")));
        Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(inTarget) & FileAttributes.ReadOnly);
        Assert.Equal("private", File.ReadAllText(inTarget));
        Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(fileTarget) & FileAttributes.ReadOnly);
        Assert.Equal("private", File.ReadAllText(fileTarget));
    }

    static bool Symlink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>An outside folder with one read-only file in it, which no sync may touch.</summary>
    string Outside(out string file)
    {
        var outside = Path.Combine(dir, "outside");
        Directory.CreateDirectory(outside);
        file = Path.Combine(outside, "private.arc");
        File.WriteAllText(file, "private");
        ReadOnly(file);
        return outside;
    }

    static void Untouched(string file)
    {
        Assert.Equal("private", File.ReadAllText(file));
        Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(file) & FileAttributes.ReadOnly);
    }

    [Fact]
    public async Task AFolderOrParentThatIsAJunctionIsNeverTouchedAndNothingIsAsked()
    {
        var outside = Outside(out var file);
        File.WriteAllText(Path.Combine(outside, "stray.arc"), "x");
        Publish(new() { ["pack_v1.arc"] = [1] });
        Assert.SkipUnless(Junction(Folder, outside), "this PC refuses to make a junction");

        Assert.Equal("the content folder is a link", await Packages().SyncAsync(() => false));
        Assert.Equal(["private.arc", "stray.arc"], Directory.GetFiles(outside).Select(Path.GetFileName).Order());
        Untouched(file);
        Assert.Empty(server.Asked);

        // the folder is a real one, but its parent (the launcher's folder) is the junction
        var parent = Path.Combine(dir, "launcher-folder");
        var elsewhere = Path.Combine(dir, "elsewhere");
        Directory.CreateDirectory(Path.Combine(elsewhere, "content"));
        File.WriteAllText(Path.Combine(elsewhere, "content", "stray.arc"), "x");
        Assert.SkipUnless(Junction(parent, elsewhere), "this PC refuses to make a junction");
        Assert.Equal("the content folder is a link", await Packages(folder: Path.Combine(parent, "content")).SyncAsync(() => false));
        Assert.Equal(["stray.arc"], Directory.GetFiles(Path.Combine(elsewhere, "content")).Select(Path.GetFileName));
        Assert.Empty(server.Asked);
    }

    [Fact]
    public async Task APartThatIsASymbolicLinkIsRemovedAndNeverWrittenThrough()
    {
        Outside(out var file);
        var part = Path.Combine(Staging, "pack_v1.arc.part");
        foreach (var served in new[] { new byte[] { 9 }, [1] })  // a body with the wrong hash first, then the right one
        {
            Directory.CreateDirectory(Staging);
            Assert.SkipUnless(Symlink(part, file), "this account may not create symbolic links");
            Publish(new() { ["pack_v1.arc"] = [1] }, served: new() { ["pack_v1.arc"] = served });

            await Packages().SyncAsync(() => false);

            Untouched(file);
            Assert.Null(new FileInfo(part).LinkTarget);
        }
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(Folder, "pack_v1.arc")));
    }

    [Fact]
    public async Task AListedFileThatIsASymbolicLinkIsReplacedByARealFileAndItsTargetIsUntouched()
    {
        Outside(out var file);
        Directory.CreateDirectory(Folder);
        var listed = Path.Combine(Folder, "pack_v1.arc");
        Assert.SkipUnless(Symlink(listed, file), "this account may not create symbolic links");
        Publish(new() { ["pack_v1.arc"] = Encoding.UTF8.GetBytes("private") });  // the target has the listed bytes: it would be trusted if the link were followed

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Null(new FileInfo(listed).LinkTarget);
        Assert.Contains("/content/files/pack_v1.arc", server.Asked);
        Untouched(file);
    }

    // a file that anything holds open without delete sharing makes the first rename fail: nothing has changed, the staged set waits for the next start
    [Fact]
    public async Task AFileHeldOpenInTheFolderBlocksTheSwapAndTheOldSetStaysWhole()
    {
        Old("held.arc", "x");
        Old("other.arc", "x");
        Publish(new() { ["pack_v1.arc"] = [1] });
        using var held = new FileStream(Path.Combine(Folder, "held.arc"), FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.NotNull(await Packages().SyncAsync(() => false));

        Assert.Equal(["held.arc", "other.arc"], Names());
        Assert.Equal(["pack_v1.arc"], Staged());
        Assert.Empty(Retired());
        Assert.Contains(log.Seen, l => l.StartsWith("The content packages were not updated and the game starts"));
    }

    // the second rename fails (a staged file is held open): the first one is undone, the old folder is back whole
    [Fact]
    public async Task AFailingSecondRenameBringsTheOldFolderBack()
    {
        Old("pack_v0.arc", "old");
        Publish(new() { ["pack_v1.arc"] = [1] });
        Directory.CreateDirectory(Staging);
        File.WriteAllBytes(Path.Combine(Staging, "pack_v1.arc"), [1]);  // finished by an earlier start
        using var held = new FileStream(Path.Combine(Staging, "pack_v1.arc"), FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.NotNull(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v0.arc"], Names());
        Assert.Empty(Retired());
        Assert.Equal("old", Text("pack_v0.arc"));
    }

    [Fact]
    public async Task AGameThatStartsDuringTheSyncStopsTheSwapAndTheStagedSetStays()
    {
        Old("pack_v0.arc", "old");
        Publish(new() { ["pack_v1.arc"] = [1] });
        var asked = 0;

        Assert.Equal("a game started during the update", await Packages().SyncAsync(() => ++asked > 1));

        Assert.Equal(["pack_v0.arc"], Names());
        Assert.Equal(["pack_v1.arc"], Staged());
        Assert.Equal(2, asked);
    }

    // the commit boundary: the last hash of the staged files is the last thing that looks at them, so everything after it is looked at again, with the files held
    [Fact]
    public async Task AStagedFileIsHeldFromItsLastHashToTheSwapSoNoWriterCanChangeItMeanwhile()
    {
        Old("pack_v0.arc", "old");
        Publish(new() { ["pack_v1.arc"] = [1] });
        var packages = Packages();
        var (writeBlocked, deleteBlocked) = (false, false);
        packages.Reached = (step, _) =>
        {
            if (step != "hash") return;
            var staged = Path.Combine(Staging, "pack_v1.arc");
            try { File.WriteAllBytes(staged, [9]); } catch (IOException) { writeBlocked = true; }
            try { File.Delete(staged); } catch (IOException) { deleteBlocked = true; }
        };

        Assert.Null(await packages.SyncAsync(() => false));

        Assert.True(writeBlocked && deleteBlocked);
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(Folder, "pack_v1.arc")));
    }

    [Fact]
    public async Task AFileThatAppearsInTheStagingFolderAfterTheLastHashStopsTheSwap()
    {
        Old("pack_v0.arc", "old");
        Publish(new() { ["pack_v1.arc"] = [1] });
        var packages = Packages();
        packages.Reached = (step, _) => { if (step == "hash") File.WriteAllBytes(Path.Combine(Staging, "extra.arc"), [2]); };

        Assert.Contains("exactly the listed files", await packages.SyncAsync(() => false));

        Assert.Equal(["pack_v0.arc"], Names());
        Assert.Empty(Retired());
    }

    [Fact]
    public async Task AGameThatStartsAfterTheLastHashStopsTheSwap()
    {
        Old("pack_v0.arc", "old");
        Publish(new() { ["pack_v1.arc"] = [1] });
        var packages = Packages();
        var running = false;
        packages.Reached = (step, _) => { if (step == "hash") running = true; };

        Assert.Equal("a game started during the update", await packages.SyncAsync(() => running));

        Assert.Equal(["pack_v0.arc"], Names());
        Assert.Empty(Retired());
    }

    // what the sync stands on cannot be swapped under it while the server is answering: the part is held exclusively, the staging folder and the profile's folder cannot be renamed
    [Fact]
    public async Task ThePartAndTheFoldersAreHeldWhileTheServerAnswers()
    {
        var body = Bytes(10_000);
        Publish(new() { ["pack_v1.arc"] = body });
        var blocked = new List<string>();
        server.OnAsk = path =>
        {
            if (path != "/content/files/pack_v1.arc") return;
            var part = Path.Combine(Staging, "pack_v1.arc.part");
            try { File.Delete(part); } catch (IOException) { blocked.Add("delete part"); }
            try { File.Move(part, part + "2"); } catch (IOException) { blocked.Add("rename part"); }
            try { Directory.Move(Staging, Staging + "2"); } catch (IOException) { blocked.Add("rename staging"); }
            try { Directory.Move(dir, dir + "2"); } catch (IOException) { blocked.Add("rename profile folder"); }
        };

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["delete part", "rename part", "rename staging", "rename profile folder"], blocked);
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v1.arc")));
    }

    // a part is kept only for a file that is still to be downloaded: a part of a file that is already right (live or staged) is deleted, not kept for ever
    [Fact]
    public async Task APartOfAFileThatIsAlreadyRightIsDeletedAndOnlyTheDownloadsKeepTheirParts()
    {
        var (a, b, c) = (Bytes(1000), Bytes(300_000), Bytes(2000));
        OldBytes("pack_a.arc", a);
        Directory.CreateDirectory(Staging);
        File.WriteAllBytes(Path.Combine(Staging, "pack_c.arc"), c);
        File.WriteAllBytes(Path.Combine(Staging, "pack_a.arc.part"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(Staging, "pack_c.arc.part"), [1, 2, 3]);
        Publish(new() { ["pack_a.arc"] = a, ["pack_b.arc"] = b, ["pack_c.arc"] = c });
        server.StallAfter["/content/files/pack_b.arc"] = 100_000;

        Assert.Contains("no data for", await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));

        Assert.Equal(["pack_a.arc", "pack_b.arc.part", "pack_c.arc"], Staged());  // no part of a or c
        server.StallAfter.Clear();
        Assert.Null(await Packages().SyncAsync(() => false));
        Assert.Equal(["pack_a.arc", "pack_b.arc", "pack_c.arc"], Names());
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public async Task ACancelWhileAFileIsHashedStopsTheSyncAndTouchesNothing()
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = new byte[300_000] });
        File.WriteAllBytes(Path.Combine(Folder, "pack_v2.arc"), new byte[300_000]);  // a file the list names, already there: it is hashed
        var packages = Packages();
        packages.Reached = (step, limit) => { if (step == "hash") limit.Cancel(); };

        Assert.Equal("it was cancelled", await packages.SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc", "pack_v2.arc"], Names());
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public async Task ACancelJustBeforeTheSwapStopsItAndTheOldFolderStays()
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = [1] });
        var packages = Packages();
        packages.Reached = (step, limit) => { if (step == "swap") limit.Cancel(); };

        Assert.Equal("it was cancelled", await packages.SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Equal(["pack_v2.arc"], Staged());  // finished, it is used at the next start
        Assert.Empty(Retired());
    }

    // the event content is optional: an interrupted swap leaves no content folder and nothing is restored; a start with a server builds the folder again, a start without one goes on with none
    [Theory]
    [InlineData("not published")]
    [InlineData("server error")]
    [InlineData("published")]
    public async Task AnInterruptedSwapLeavesNoContentWhichTheNextStartBuildsAgainOrDoesWithout(string server_)
    {
        var retired = Folder + ".old-1a2b3c4d";
        Directory.CreateDirectory(retired);
        File.WriteAllText(Path.Combine(retired, "pack_v1.arc"), "old");
        if (server_ == "server error") server.Status["/content/list"] = HttpStatusCode.InternalServerError;
        if (server_ == "published") Publish(new() { ["pack_v1.arc"] = Encoding.UTF8.GetBytes("new") });

        await Packages().SyncAsync(() => false);

        Assert.Empty(Retired());
        if (server_ == "published") Assert.Equal("new", Text("pack_v1.arc"));
        else Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public async Task EveryRetiredFolderOfEarlierSwapsIsDeletedAtTheStartAndTheContentFolderIsKept()
    {
        Old("pack_v1.arc", "new");
        foreach (var name in new[] { ".old-aaaaaaaa", ".old-bbbbbbbb" })
        {
            Directory.CreateDirectory(Folder + name);
            File.WriteAllText(Path.Combine(Folder + name, "pack_v0.arc"), "older");
        }

        Assert.Null(await Packages().SyncAsync(() => false));  // nothing published

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Empty(Retired());
    }

    // only a directory named exactly like a retired folder is the sweep's: whatever else the player keeps beside the content folder survives, also with no list
    [Fact]
    public async Task OnlyDirectoriesNamedLikeARetiredFolderAreSweptAndLookalikesSurvive()
    {
        Old("pack_v1.arc", "kept");
        var real = Folder + ".old-0a1b2c3d";
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "x.arc"), "x");
        var lookalikeFolders = new[] { ".old-backup", ".old-0a1b2c3", ".old-0a1b2c3d0", ".old-" };
        foreach (var name in lookalikeFolders) { Directory.CreateDirectory(Folder + name); File.WriteAllText(Path.Combine(Folder + name, "mine.txt"), "mine"); }
        var lookalikeFiles = new[] { ".old-notes.txt", ".old-0a1b2c3e" };
        foreach (var name in lookalikeFiles) File.WriteAllText(Folder + name, "mine");

        Assert.Null(await Packages().SyncAsync(() => false));  // nothing published

        Assert.False(Directory.Exists(real));
        Assert.All(lookalikeFolders, name => Assert.Equal(["mine.txt"], NamesIn(Folder + name)));
        Assert.All(lookalikeFiles, name => Assert.Equal("mine", File.ReadAllText(Folder + name)));
        Assert.Equal(["pack_v1.arc"], Names());
    }

    // no content folder was checked, so none may be retired or deleted: one that appears before the swap makes the swap fail and stays whole
    [Fact]
    public async Task AContentFolderThatAppearsWhereNoneWasCheckedIsNeverRetiredOrDeleted()
    {
        Publish(new() { ["pack_v1.arc"] = [1] });
        var packages = Packages();
        packages.Reached = (step, _) =>
        {
            if (step != "swap") return;
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Path.Combine(Folder, "mine.arc"), "mine");
        };

        Assert.NotNull(await packages.SyncAsync(() => false));

        Assert.Equal(["mine.arc"], Names());
        Assert.Equal("mine", Text("mine.arc"));
        Assert.Empty(Retired());
        Assert.Equal(["pack_v1.arc"], Staged());
    }

    // the folder that was retired must be the checked one: a replacement made after the checks is put back whole, never deleted
    [Fact]
    public async Task AContentFolderReplacedAfterTheChecksIsPutBackAndNeverDeleted()
    {
        Old("pack_v0.arc", "old");
        Publish(new() { ["pack_v1.arc"] = [1] });
        var packages = Packages();
        packages.Reached = (step, _) =>
        {
            if (step != "release") return;
            Directory.Move(Folder, Folder + "-aside");
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Path.Combine(Folder, "mine.arc"), "mine");
        };

        var why = await packages.SyncAsync(() => false);

        Assert.Contains("replaced during the swap", why);
        Assert.Contains("it was put back", why);
        Assert.Equal(["mine.arc"], Names());
        Assert.Equal("mine", Text("mine.arc"));
        Assert.Empty(Retired());
        Assert.Equal(["pack_v0.arc"], NamesIn(Folder + "-aside"));
        Assert.Equal(["pack_v1.arc"], Staged());
    }

    // a signed empty list is a committed update: a missing list at the next start never brings content back
    [Fact]
    public async Task ASignedEmptyUpdateStaysEmptyAtTheNextStartWhenTheListIsGone()
    {
        Old("pack_v0.arc", "old");
        PublishList("""{"packages":[]}"""u8.ToArray());
        Assert.Null(await Packages().SyncAsync(() => false));
        server.Bodies.Clear();

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.True(Directory.Exists(Folder));
        Assert.Empty(Names());
    }

    // a retired folder that cannot be deleted (a file of it has another name too and is read-only) stays and is tried again at every start; its name is its own, so later updates are never in its way
    [Fact]
    public async Task ARetiredFolderThatCannotBeDeletedNeverStandsInTheWayOfLaterUpdates()
    {
        Outside(out var file);
        Old("pack_v0.arc", "old");
        Assert.SkipUnless(HardLink(Path.Combine(Folder, "stray.arc"), file), "this PC refuses to make a hard link");
        Publish(new() { ["pack_v1.arc"] = [1] });
        Assert.Null(await Packages().SyncAsync(() => false));
        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Equal(["stray.arc"], NamesIn(Assert.Single(Retired())));

        Publish(new() { ["pack_v2.arc"] = [2] });
        Assert.Null(await Packages().SyncAsync(() => false));
        Assert.Equal(["pack_v2.arc"], Names());
        Assert.Single(Retired());  // the second one was deleted whole; the first still holds the stray

        PublishList("""{"packages":[]}"""u8.ToArray());
        Assert.Null(await Packages().SyncAsync(() => false));
        server.Bodies.Clear();
        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.True(Directory.Exists(Folder));
        Assert.Empty(Names());
        Untouched(file);
    }

    // the game is asked first at the commit boundary and nothing that follows may be stale: a content folder that was replaced during that check is never retired or deleted, and neither is a staged set that gained a file
    [Fact]
    public async Task AContentFolderReplacedDuringTheGameCheckIsNeverSwappedOrDeleted()
    {
        Old("pack_v0.arc", "old");
        Publish(new() { ["pack_v1.arc"] = [1] });
        var calls = 0;

        var why = await Packages().SyncAsync(() =>
        {
            if (++calls == 2)
            {
                Directory.Move(Folder, Folder + "-aside");
                Directory.CreateDirectory(Folder);
                File.WriteAllText(Path.Combine(Folder, "mine.arc"), "mine");
            }
            return false;
        });

        Assert.Contains("replaced", why);
        Assert.Equal(["mine.arc"], Names());
        Assert.Equal("mine", Text("mine.arc"));
        Assert.Empty(Retired());
        Assert.Equal(["pack_v0.arc"], NamesIn(Folder + "-aside"));
    }

    [Fact]
    public async Task AFileAddedToTheStagingFolderDuringTheGameCheckStopsTheSwap()
    {
        Old("pack_v0.arc", "old");
        Publish(new() { ["pack_v1.arc"] = [1] });
        var calls = 0;

        var why = await Packages().SyncAsync(() => { if (++calls == 2) File.WriteAllBytes(Path.Combine(Staging, "extra.arc"), [2]); return false; });

        Assert.Contains("exactly the listed files", why);
        Assert.Equal(["pack_v0.arc"], Names());
        Assert.Empty(Retired());
    }

    // a cancel is looked at between the entries of a cleanup: before the swap it stops the sync, after a committed swap the rest is left for the next start (the renames themselves are never cut)
    [Fact]
    public async Task ACancelStopsACleanupBetweenEntriesAndAfterTheSwapLeavesTheRestForTheNextStart()
    {
        Old("pack_v0.arc", "old");
        Directory.CreateDirectory(Staging);
        File.WriteAllText(Path.Combine(Staging, "junk.tab"), "junk");
        Publish(new() { ["pack_v1.arc"] = [1] });
        var packages = Packages();
        packages.Reached = (step, limit) => { if (step == "remove") limit.Cancel(); };

        Assert.Equal("it was cancelled", await packages.SyncAsync(() => false));

        Assert.Equal(["pack_v0.arc"], Names());
        Assert.Equal(["junk.tab"], Staged());  // not even the first entry was removed

        packages = Packages();
        packages.Reached = (step, limit) => { if (step == "remove" && Retired().Length > 0) limit.Cancel(); };
        Assert.Null(await packages.SyncAsync(() => false));  // the swap was committed: done, whatever the cleanup left
        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Equal(["pack_v0.arc"], NamesIn(Retired().Single()));

        Assert.Null(await Packages().SyncAsync(() => false));
        Assert.Empty(Retired());
        Assert.Equal(["pack_v1.arc"], Names());
    }

    // a read-only flag is cleared only on a file that has no other name: on a hard-linked one it would clear it on the outside file as well, so it stays
    [Fact]
    public async Task ACleanupNeverChangesTheAttributesOfAFileThatHasAnotherName()
    {
        Outside(out var file);
        Old("pack_v0.arc", "old");
        Assert.SkipUnless(HardLink(Path.Combine(Folder, "stray.arc"), file), "this PC refuses to make a hard link");
        Publish(new() { ["pack_v1.arc"] = [1] });

        Assert.Null(await Packages().SyncAsync(() => false));

        Untouched(file);
        Assert.Equal(["pack_v1.arc"], Names());
    }

    [Fact]
    public async Task AFileWhoseStoredNameDiffersInCaseOnlyIsDownloadedAgainUnderTheExactName()
    {
        Old("Pack_V1.arc", "same");
        Publish(new() { ["pack_v1.arc"] = Encoding.UTF8.GetBytes("same") });

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());  // by stored name, ordinal
        Assert.Contains("/content/files/pack_v1.arc", server.Asked);
    }

    // a signed list that is malformed in any of these ways must never read as a valid (empty) one
    [Theory]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}"}]}],"packages":[]}""")]  // a member twice
    [InlineData("""{"packages":[],"packages":[]}""")]
    [InlineData("""{"packages":[{"name":"p","files":[{"name":"x.arc","size":1,"sha256":"{0}"}]}]}""")]  // no version
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","sha256":"{0}"}]}]}""")]  // no size
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1}]}]}""")]  // no hash
    [InlineData("""{"packages":[{"version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}"}]}]}""")]  // no name
    [InlineData("""{"Packages":[]}""")]  // another case
    [InlineData("""{"packages":[{"name":"p","Version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[],"extra":1}""")]  // an unknown member
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}","mode":"x"}]}]}""")]
    [InlineData("""{}""")]
    [InlineData("""[]""")]
    public async Task AMalformedSignedListIsRefusedWholeAndTheOldFolderStays(string json)
    {
        Old("pack_v1.arc", "old");
        PublishList(Encoding.UTF8.GetBytes(json.Replace("{0}", new string('a', 64))));

        Assert.NotNull(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Equal("old", Text("pack_v1.arc"));
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public async Task AFolderThatIsNotAbsoluteIsNeverUsed()
    {
        Publish(new() { ["pack_v1.arc"] = [1] });

        Assert.Equal("the content folder is not an absolute path", await Packages(folder: "content").SyncAsync(() => false));

        Assert.Empty(server.Asked);
        Assert.False(Directory.Exists("content"));
    }

    static bool HardLink(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /H \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        p!.WaitForExit();
        return File.Exists(link);
    }

    // a part that has another name too is never appended to: that would change the other file
    [Fact]
    public async Task AHardLinkedPartIsNeverAppendedToAndTheOtherNameIsUnchanged()
    {
        var other = Path.Combine(dir, "other-name.bin");
        File.WriteAllBytes(other, [7, 7, 7]);
        Directory.CreateDirectory(Staging);
        Assert.SkipUnless(HardLink(Path.Combine(Staging, "pack_v1.arc.part"), other), "this PC refuses to make a hard link");
        var body = Bytes(10_000);
        Publish(new() { ["pack_v1.arc"] = body });

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal([7, 7, 7], File.ReadAllBytes(other));
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v1.arc")));
    }

    [Fact]
    public async Task TheDownloadReportsItsProgressFromZeroToTheBytesToDownloadAndSkipsFilesThatAlreadyMatch()
    {
        var big = new byte[3 << 20];
        Old("same.arc", "kept");
        Publish(new() { ["pack_v2.arc"] = big, ["same.arc"] = Encoding.UTF8.GetBytes("kept") });
        var seen = new List<(long Done, long Total)>();

        Assert.Null(await Packages().SyncAsync(() => false, (done, total) => seen.Add((done, total))));

        Assert.Equal((0, big.Length), seen[0]);
        Assert.Equal((big.Length, big.Length), seen[^1]);
        Assert.All(seen, s => Assert.Equal(big.Length, s.Total));  // the file that matched is not in the total
        Assert.Equal(seen.OrderBy(s => s.Done), seen);
    }

    // a stale part (longer than the file, or whole and wrong) is not progress: the bytes done are always between 0 and the total
    [Theory]
    [InlineData(400_000)]
    [InlineData(300_000)]
    public async Task AStalePartNeverReportsMoreThanTheTotalOrACompletionBeforeItIsChecked(int partLength)
    {
        var body = Bytes(300_000);
        Directory.CreateDirectory(Staging);
        File.WriteAllBytes(Path.Combine(Staging, "pack_v2.arc.part"), new byte[partLength]);
        Publish(new() { ["pack_v2.arc"] = body });
        var seen = new List<(long Done, long Total)>();

        Assert.Null(await Packages().SyncAsync(() => false, (done, total) => seen.Add((done, total))));

        Assert.All(seen, s => Assert.InRange(s.Done, 0, s.Total));
        Assert.Equal((0, body.Length), seen[0]);
        Assert.Equal((body.Length, body.Length), seen[^1]);
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
    }

    [Fact]
    public async Task NothingIsReportedWhenNothingHasToBeDownloaded()
    {
        PublishList("""{"packages":[]}"""u8.ToArray());
        var seen = 0;
        Assert.Null(await Packages().SyncAsync(() => false, (_, _) => seen++));
        Assert.Equal(0, seen);
    }

    [Fact]
    public async Task AListSignedWithAnotherKeyIsRefusedAndNothingChanges()
    {
        Old("pack_v1.arc", "old");
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Publish(new() { ["pack_v2.arc"] = [1] }, other);

        Assert.NotNull(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Equal("old", Text("pack_v1.arc"));
        Assert.DoesNotContain("/content/files/pack_v2.arc", server.Asked);
        Assert.Contains(log.Seen, l => l.StartsWith("The content packages were not updated and the game starts"));
    }

    [Fact]
    public async Task AFileThatDoesNotMatchTheListKeepsEveryOldFileAndDeletesItsOwnPart()
    {
        Old("pack_v1.arc", "old"); Old("pack_v1.tab", "old");
        Publish(new() { ["pack_v2.arc"] = [1, 2, 3], ["pack_v2.tab"] = [4, 5] }, served: new() { ["pack_v2.arc"] = [1, 2, 3], ["pack_v2.tab"] = [4, 6] });  // the second file's hash is wrong

        var why = await Packages().SyncAsync(() => false);

        Assert.Contains("pack_v2.tab", why!);
        // the first one that was good is not put in place either (a pair is never half new): it waits in the staging folder, the wrong one is gone
        Assert.Equal(["pack_v1.arc", "pack_v1.tab"], Names());
        Assert.Equal(["pack_v2.arc"], Staged());
        Assert.Equal("old", Text("pack_v1.tab"));

        server.Bodies["/content/files/pack_v2.tab"] = [4, 5];  // the server is mended: the staged file is used, not downloaded again
        server.Asked.Clear();
        Assert.Null(await Packages().SyncAsync(() => false));
        Assert.Equal(["pack_v2.arc", "pack_v2.tab"], Names());
        Assert.DoesNotContain("/content/files/pack_v2.arc", server.Asked);
    }

    [Fact]
    public async Task ABodyLongerThanTheListSaysIsStoppedAndLeavesNoPart()
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = [1, 2, 3] }, served: new() { ["pack_v2.arc"] = [1, 2, 3, 4, 5, 6] });

        Assert.Contains("longer than the list says", await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
    }

    [Fact]
    public async Task AListLongerThanTheLimitIsRefusedBeforeItsSignatureIsRead()
    {
        Old("pack_v1.arc", "old");
        PublishList(new byte[70 * 1024]);

        Assert.Contains("too long", await Packages().SyncAsync(() => false));

        Assert.DoesNotContain("/content/list.sig", server.Asked);
        Assert.Equal(["pack_v1.arc"], Names());
    }

    [Theory]
    [InlineData("/content/list.sig")]
    [InlineData("/content/list")]
    [InlineData("/content/files/pack_v2.arc")]
    public async Task AServerErrorOnTheListTheSignatureOrAFileKeepsTheOldFilesAndTheGameStarts(string path)
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = [1, 2, 3] });
        server.Status[path] = HttpStatusCode.InternalServerError;

        Assert.NotNull(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Contains(log.Seen, l => l.StartsWith("The content packages were not updated and the game starts"));
    }

    [Fact]
    public async Task AnEmptyListEmptiesTheFolderAndAMissingListLeavesItAlone()
    {
        Old("pack_v1.arc", "old");
        Assert.Null(await Packages().SyncAsync(() => false));  // nothing is published: 404
        Assert.Equal(["pack_v1.arc"], Names());

        PublishList("""{"packages":[]}"""u8.ToArray());
        Assert.Null(await Packages().SyncAsync(() => false));
        Assert.Empty(Names());
    }

    [Fact]
    public async Task NothingIsAskedOrTouchedWhileAGameRuns()
    {
        Old("pack_v1.arc", "old");
        PublishList("""{"packages":[]}"""u8.ToArray());

        Assert.Equal("a game runs", await Packages().SyncAsync(() => true));

        Assert.Empty(server.Asked);
        Assert.Equal(["pack_v1.arc"], Names());
    }

    [Fact]
    public async Task AServerThatNeverAnswersAFileIsGivenUpAndTheOldFilesStay()
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = [1, 2, 3] });
        server.Hang.Add("/content/files/pack_v2.arc");

        Assert.Contains("no data for", await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
    }

    [Fact]
    public async Task ASlowServerThatKeepsSendingIsNeverCutHoweverLongItTakes()
    {
        var body = Bytes(100_000);
        Publish(new() { ["pack_v2.arc"] = body });
        server.Drip["/content/files/pack_v2.arc"] = (10_000, TimeSpan.FromMilliseconds(200));  // two seconds in all, never quiet for one

        Assert.Null(await Packages(TimeSpan.FromSeconds(1)).SyncAsync(() => false));

        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
        Assert.Single(server.Asked, "/content/files/pack_v2.arc");
    }

    [Fact]
    public async Task ADownloadThatStopsInTheMiddleIsTriedAgainFromThere()
    {
        var body = Bytes(100_000);
        Publish(new() { ["pack_v2.arc"] = body });
        server.StallAfter["/content/files/pack_v2.arc"] = 40_000;
        var asked = 0;
        server.OnAsk = path => { if (path == "/content/files/pack_v2.arc" && ++asked == 2) server.StallAfter.Clear(); };

        Assert.Null(await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));

        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
        Assert.Equal([null, "bytes=40000-"], server.Ranges.Skip(2));
    }

    [Theory]
    [InlineData(40_000)]
    [InlineData(null)]  // never answers
    public async Task ADownloadThatStaysQuietIsGivenUpAfterFourAttemptsAndTheStartGoesOn(int? stopsAt)
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = Bytes(100_000) });
        if (stopsAt is { } at) server.StallAfter["/content/files/pack_v2.arc"] = at;
        else server.Hang.Add("/content/files/pack_v2.arc");

        Assert.Contains("no data for", await Packages(TimeSpan.FromMilliseconds(300)).SyncAsync(() => false));

        Assert.Equal(4, server.Asked.Count(p => p == "/content/files/pack_v2.arc"));
        Assert.Equal(["pack_v1.arc"], Names());
        if (stopsAt is { } loaded) Assert.Equal(loaded, new FileInfo(Path.Combine(Staging, "pack_v2.arc.part")).Length);
    }

    [Fact]
    public async Task ALineThatKeepsBreakingButGetsFurtherEachTimeIsNotGivenUp()
    {
        var body = Bytes(8 << 20);
        Publish(new() { ["pack_v2.arc"] = body });
        const int step = 3 << 19;  // 1.5 MiB further at each attempt: six attempts
        var asked = 0;
        server.OnAsk = path => { if (path == "/content/files/pack_v2.arc") server.StallAfter[path] = ++asked * step; };

        Assert.Null(await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));

        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
        Assert.Equal(6, asked);
    }

    [Fact]
    public async Task ACancelDuringTheDownloadKeepsTheOldFolderAndWhatWasLoaded()
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = Bytes(100_000) });
        server.StallAfter["/content/files/pack_v2.arc"] = 40_000;
        using var cancel = new CancellationTokenSource();

        cancel.CancelAfter(TimeSpan.FromSeconds(2));  // long after the 40,000 bytes are there, long before the 30 s of quiet

        var why = await Packages().SyncAsync(() => false, cancel: cancel.Token);

        Assert.Equal("it was cancelled", why);
        Assert.Equal(["pack_v1.arc"], Names());
        Assert.InRange(new FileInfo(Path.Combine(Staging, "pack_v2.arc.part")).Length, 1, 40_000);
    }

    [Theory]
    [InlineData("https://server.test", "abc123", "hr_session=abc123")]
    [InlineData("https://server.test", null, null)]  // signed out
    [InlineData("http://server.test", "abc123", null)]  // never in clear text
    public async Task EveryContentRequestCarriesTheSignInOverHttpsOnly(string server_, string? session, string? sent)
    {
        Publish(new() { ["pack_v2.arc"] = Bytes(10_000), ["pack_v2.tab"] = [1] });
        var packages = new ContentPackages(Folder, ECDsa.Create(key.ExportParameters(false)), new HttpClient(server) { BaseAddress = new Uri(server_) }, log);

        Assert.Null(await packages.SyncAsync(() => false, session: () => session));

        Assert.Contains("/content/list.sig", server.Asked);
        Assert.Contains("/content/files/pack_v2.tab", server.Asked);
        Assert.All(server.Cookies, c => Assert.Equal(sent, c));
    }

    [Fact]
    public async Task ANewSignInDuringASyncIsSentFromTheNextRequestOn()
    {
        Publish(new() { ["pack_v1.arc"] = [1] });
        var session = "one";
        server.OnAsk = path => { if (path == "/content/list.sig") session = "two"; };

        Assert.Null(await Packages().SyncAsync(() => false, session: () => session, cancel: TestContext.Current.CancellationToken));

        Assert.Equal(["hr_session=one", "hr_session=one", "hr_session=two"], server.Cookies);
    }

    [Fact]
    public async Task ASignedOutRefusalKeepsTheContentThatIsThere()
    {
        Publish(new() { ["pack_v1.arc"] = [1] });
        var packages = Packages();
        Assert.Null(await packages.SyncAsync(() => false, session: () => "one"));
        Publish(new() { ["pack_v2.arc"] = [2] });
        server.Status["/content/list"] = HttpStatusCode.Unauthorized;

        Assert.NotNull(await packages.SyncAsync(() => false, session: () => "one"));

        Assert.Equal(["pack_v1.arc"], Names());  // a start goes on with what is there
        server.Status.Clear();
        Assert.Null(await packages.SyncAsync(() => false, session: () => "two"));
    }

    [Theory]
    [InlineData("""{"error":"banned"}""", 1)]
    [InlineData("<html>Just a moment…</html>", 2)]  // another 403, as of the bot protection
    public async Task ABannedAccountIsNotAskedAgainWithTheSameSignIn(string body, int asked)
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = [1] });
        server.Status["/content/list"] = HttpStatusCode.Forbidden;
        server.ErrorBody = body;
        var packages = Packages();

        Assert.NotNull(await packages.SyncAsync(() => false, session: () => "one"));
        Assert.NotNull(await packages.SyncAsync(() => false, session: () => "one"));

        Assert.Equal(asked, server.Asked.Count);
        Assert.Equal(["pack_v1.arc"], Names());
        server.Status.Clear();
        Assert.Null(await packages.SyncAsync(() => false, session: () => "two"));
    }

    [Fact]
    public async Task TheContentClientFollowsNoRedirectSoTheSignInStaysWithTheServer()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var answered = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var request = new byte[4096];
            _ = await stream.ReadAsync(request);
            await stream.WriteAsync("HTTP/1.1 302 Found\r\nLocation: http://elsewhere.invalid/content/list\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
        });
        using var http = LauncherServices.ContentClient(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"));

        using var answer = await http.GetAsync("/content/list");

        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        await answered;
    }

    [Fact]
    public async Task AServerThatIgnoresRangeAndBreaksAtChangingPlacesIsGivenUp()
    {
        Publish(new() { ["pack_v2.arc"] = Bytes(8 << 20) });
        server.IgnoreRange = true;
        var asked = 0;
        server.OnAsk = path => { if (path == "/content/files/pack_v2.arc") server.Cut[path] = ++asked % 2 == 1 ? 3 << 20 : 1 << 20; };

        Assert.Contains("ended early", await Packages(TimeSpan.FromSeconds(1)).SyncAsync(() => false));

        Assert.Equal(4, asked);
    }

    [Fact]
    public async Task AWholeFileAnswerThatEndsEarlyWithoutALengthIsResumed()
    {
        var body = Bytes(100_000);
        Publish(new() { ["pack_v2.arc"] = body });
        server.Cut["/content/files/pack_v2.arc"] = 40_000;
        var asked = 0;
        server.OnAsk = path => { if (path == "/content/files/pack_v2.arc" && ++asked == 2) server.Cut.Clear(); };

        Assert.Null(await Packages(TimeSpan.FromSeconds(1)).SyncAsync(() => false));

        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
        Assert.Equal([null, "bytes=40000-"], server.Ranges.Skip(2));
    }

    [Fact]
    public async Task AListThatOnlyTricklesDoesNotHoldTheStart()
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = [1] });
        server.Drip["/content/list"] = (1, TimeSpan.FromMilliseconds(100));  // never quiet for the stall limit, and twenty seconds in all

        Assert.Contains("not there after", await Packages(TimeSpan.FromSeconds(1)).SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.Single(server.Asked);
    }

    [Fact]
    public async Task APartThatIsWholeNeedsNoRoomAndNoDownload()
    {
        var body = Bytes(10_000);
        Publish(new() { ["pack_v2.arc"] = body });
        Directory.CreateDirectory(Staging);
        File.WriteAllBytes(Path.Combine(Staging, "pack_v2.arc.part"), body);
        var packages = Packages();
        packages.FreeSpace = _ => 0;

        Assert.Null(await packages.SyncAsync(() => false));

        Assert.DoesNotContain("/content/files/pack_v2.arc", server.Asked);
    }

    [Fact]
    public async Task TheAddOnsDownloadIsCountedToo()
    {
        PublishAddOn(15);
        Assert.Null(await Packages().SyncAsync(() => false));
        server.Bodies.Clear();
        server.Asked.Clear();
        List<(string Name, Dictionary<string, byte[]> Files)> packages = [("community", new() { ["community_v15.arc"] = [1, 15], ["community_v15.tab"] = [2] }), ("mandarin_flocks", new() { ["flocks.arc"] = [3, 3, 3], ["flocks.tab"] = [4] })];
        var entries = packages.Select(p => $$"""{"name":"{{p.Name}}","version":{{(p.Name == "community" ? 15 : 2)}},"files":[{{string.Join(",", p.Files.Select(f => $$"""{"name":"{{f.Key}}","size":{{f.Value.Length}},"sha256":"{{Sha(f.Value)}}"}"""))}}]}""");
        PublishList(Encoding.UTF8.GetBytes($$"""{"packages":[{{string.Join(",", entries)}}]}"""));
        foreach (var (name, body) in packages.SelectMany(p => p.Files)) server.Bodies["/content/files/" + name] = body;
        var seen = new List<(long Done, long Total)>();

        Assert.Null(await Packages().SyncAsync(() => false, (done, total) => seen.Add((done, total))));

        Assert.Equal((3, 3), seen[^1]);
    }

    [Fact]
    public void AFileOfUpToFourGibibytesMayBeListed()
    {
        static byte[] List(long size) => Encoding.UTF8.GetBytes($$"""{"packages":[{"name":"p","version":1,"files":[{"name":"p_v1.arc","size":{{size}},"sha256":"{{new string('a', 64)}}"}]}]}""");

        ContentPackages.Parse(List(4L << 30));
        Assert.Throws<InvalidDataException>(() => ContentPackages.Parse(List((4L << 30) + 1)));
    }

    [Fact]
    public async Task ADownloadThatStoppedIsResumedAtTheNextStartWithARangeRequest()
    {
        var body = Bytes(300_000);
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = body });
        server.StallAfter["/content/files/pack_v2.arc"] = 100_000;

        Assert.Contains("no data for", await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));
        Assert.Equal(["pack_v1.arc"], Names());  // the old file stays
        Assert.Equal(["pack_v2.arc.part"], Staged());  // the cut-short part is kept
        Assert.Equal(100_000, new FileInfo(Path.Combine(Staging, "pack_v2.arc.part")).Length);

        server.StallAfter.Clear();
        server.Ranges.Clear();
        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["bytes=100000-"], server.Ranges.Where(r => r is not null));
        Assert.Equal(["pack_v2.arc"], Names());
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
    }

    [Fact]
    public async Task AServerThatIgnoresRangeStartsTheFileOverAndAWrongPartIsDeletedWhenTheHashFails()
    {
        var body = Bytes(50_000);
        Publish(new() { ["pack_v2.arc"] = body });
        server.IgnoreRange = true;
        Directory.CreateDirectory(Staging);
        File.WriteAllBytes(Path.Combine(Staging, "pack_v2.arc.part"), body[..20_000]);

        Assert.Null(await Packages().SyncAsync(() => false));
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));

        // a part that is not the start of the file: the whole file ends with the wrong hash, the part goes, the next start downloads it clean
        File.Delete(Path.Combine(Folder, "pack_v2.arc"));
        server.IgnoreRange = false;
        Directory.CreateDirectory(Staging);
        File.WriteAllBytes(Path.Combine(Staging, "pack_v2.arc.part"), Bytes(20_000).Select(b => (byte)~b).ToArray());
        Assert.Contains("does not match", await Packages().SyncAsync(() => false));
        Assert.Empty(Names());
        Assert.Empty(Staged());
        Assert.Null(await Packages().SyncAsync(() => false));
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
    }

    [Fact]
    public async Task ASignedListWithANullEntryIsRefusedAndNothingChanges()
    {
        Old("pack_v1.arc", "old");
        foreach (var json in new[] { """{"packages":[null]}""", """{"packages":[{"name":"p","version":1,"files":[null]}]}""", """{"packages":null}""" })
        {
            PublishList(Encoding.UTF8.GetBytes(json));
            Assert.NotNull(await Packages().SyncAsync(() => false));
            Assert.Equal(["pack_v1.arc"], Names());
        }
    }

    [Fact]
    public async Task AListWithAByteOrderMarkIsReadAfterItsSignatureIsChecked()
    {
        Publish(new() { ["pack_v1.arc"] = [1] });
        var plain = server.Bodies["/content/list"];
        PublishList([.. "\uFEFF"u8, .. plain]);

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
    }

    [Theory]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"..\\x.arc","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.exe","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc\n","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p\n","version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}\n"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}"},{"name":"X.ARC","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1,"sha256":"nothex"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":0,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}"}]},{"name":"P","version":2,"files":[{"name":"y.arc","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[null]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[null]}]}""")]
    [InlineData("""{"nothing":[]}""")]
    public void AListWithAnInvalidEntryIsRefusedWhole(string json) =>
        Assert.Throws<InvalidDataException>(() => ContentPackages.Parse(Encoding.UTF8.GetBytes(json.Replace("{0}", new string('a', 64)))));

    [Fact]
    public void AtMost32PackagesAreAccepted()
    {
        var hash = new string('b', 64);
        string One(int i) => "{\"name\":\"p" + i + "\",\"version\":" + i + ",\"files\":[{\"name\":\"p" + i + ".arc\",\"size\":1,\"sha256\":\"" + hash + "\"}]}";
        string List(int n) => "{\"packages\":[" + string.Join(",", Enumerable.Range(0, n).Select(One)) + "]}";
        Assert.Equal(32, ContentPackages.Parse(Encoding.UTF8.GetBytes(List(32))).Count);
        Assert.Throws<InvalidDataException>(() => ContentPackages.Parse(Encoding.UTF8.GetBytes(List(33))));
    }

    static readonly string[] FlockFiles = ["flocks.arc", "flocks.tab"], NoFiles = [];
    /// <summary>Where the add-on's package is while the game is to mount it, and while it is not.</summary>
    string Mounted => Path.Combine(Folder, "mandarin_flocks");
    string Parked => Folder + ".flocks";

    static string[] CommunityFiles(int version) => [$"community_v{version}.arc", $"community_v{version}.tab"];

    /// <summary>Publishes the permanent package in <paramref name="version"/> and, unless <paramref name="flocks"/> is false, the add-on's package.</summary>
    void PublishAddOn(int version, bool flocks = true, string permanent = "community")
    {
        List<(string Name, Dictionary<string, byte[]> Files)> packages = [(permanent, new() { [$"community_v{version}.arc"] = [1, (byte)version], [$"community_v{version}.tab"] = [2] })];
        if (flocks) packages.Add(("mandarin_flocks", new() { ["flocks.arc"] = [3], ["flocks.tab"] = [4] }));
        var entries = packages.Select(p => $$"""{"name":"{{p.Name}}","version":{{(p.Name == permanent ? version : 1)}},"files":[{{string.Join(",", p.Files.Select(f => $$"""{"name":"{{f.Key}}","size":{{f.Value.Length}},"sha256":"{{Sha(f.Value)}}"}"""))}}]}""");
        PublishList(Encoding.UTF8.GetBytes($$"""{"packages":[{{string.Join(",", entries)}}]}"""));
        foreach (var (name, body) in packages.SelectMany(p => p.Files)) server.Bodies["/content/files/" + name] = body;
    }

    /// <summary>A file of the mounted add-on's package held open: its folder cannot be renamed.</summary>
    FileStream HoldFlocks() => new(Path.Combine(Mounted, "flocks.arc"), FileMode.Open, FileAccess.Read, FileShare.Read);

    // the package that cannot be moved out stays mounted: with the switch on it is reported, with it off it is not and the log says so
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]  // no list published
    [InlineData(false, false)]
    public async Task AHeldAddOnsPackageStaysMountedAndIsReportedOnlyWithTheSwitchOn(bool on, bool published)
    {
        PublishAddOn(15);
        var packages = Packages();
        Assert.Null(await packages.SyncAsync(() => false, flocks: true));
        if (!published) server.Bodies.Clear();
        using var held = HoldFlocks();

        Assert.Null(await packages.SyncAsync(() => false, flocks: on));

        Assert.Equal((15, on), packages.Mounted);
        Assert.Equal(CommunityFiles(15), Names());
        Assert.Equal(FlockFiles, NamesIn(Mounted));
        Assert.Contains(log.Seen, l => l.Contains("could not be moved out"));
        Assert.Equal(!on, log.Seen.Any(l => l.Contains("is not reported as on")));
    }

    [Fact]
    public async Task TheAddOnsPackageIsNotMountedWhenThePermanentOneIsNotKnown()
    {
        PublishAddOn(15, permanent: "other");
        var packages = Packages();

        Assert.Null(await packages.SyncAsync(() => false, flocks: true));

        Assert.Equal((0, false), packages.Mounted);
        Assert.False(Directory.Exists(Mounted));
    }

    [Fact]
    public async Task TheListBesideTheFolderIsWrittenOnlyWhenItChangesAndAFailedWriteKeepsTheOldOne()
    {
        PublishAddOn(15);
        var packages = Packages();
        Assert.Null(await packages.SyncAsync(() => false));
        var record = Folder + ".list";
        var untouched = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(record, untouched);
        Assert.Null(await packages.SyncAsync(() => false));
        Assert.Equal(untouched, File.GetLastWriteTimeUtc(record));

        var old = File.ReadAllBytes(record);
        PublishAddOn(16);
        using (new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Null(await packages.SyncAsync(() => false));

        Assert.Equal((16, false), packages.Mounted);
        Assert.Equal(old, File.ReadAllBytes(record));
    }

    [Fact]
    public async Task AfterACancelTheContentThatIsThereIsStillReported()
    {
        PublishAddOn(15);
        Assert.Null(await Packages().SyncAsync(() => false));
        var packages = Packages();
        packages.Reached = (step, limit) => { if (step == "hash") limit.Cancel(); };

        Assert.Equal("it was cancelled", await packages.SyncAsync(() => false));

        Assert.Equal(15, packages.Mounted.Version);
    }

    [Fact]
    public async Task TheCheckAfterAFailureDoesNotHashAFileAgain()
    {
        PublishAddOn(15);
        Assert.Null(await Packages().SyncAsync(() => false));
        File.Delete(Path.Combine(Parked, "flocks.arc"));
        server.Status["/content/files/flocks.arc"] = HttpStatusCode.InternalServerError;
        var packages = Packages();
        var hashed = 0;
        packages.Reached = (step, _) => { if (step == "hash") hashed++; };

        Assert.NotNull(await packages.SyncAsync(() => false));

        Assert.Equal(15, packages.Mounted.Version);
        Assert.Equal(3, hashed);  // the two files of the permanent package and the one left of the add-on's
    }

    /// <summary>The content folder holds the permanent package, and the add-on's package is in it (<paramref name="on"/>) or outside it, whole.</summary>
    void Holds(int version, bool on)
    {
        Assert.Equal(CommunityFiles(version), Names());
        Assert.Equal(on ? FlockFiles : NoFiles, NamesIn(Mounted));
        Assert.Equal(on ? NoFiles : FlockFiles, NamesIn(Parked));
    }

    [Fact]
    public async Task TheAddOnsPackageIsInTheContentFolderOnlyWhileItsSwitchIsOnAndASwitchMovesNothingElse()
    {
        PublishAddOn(15);
        var packages = Packages();
        Assert.Null(await packages.SyncAsync(() => false));
        Assert.Equal((15, false), packages.Mounted);
        Holds(15, on: false);
        var untouched = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(Folder, "community_v15.arc"), untouched);
        server.Asked.Clear();

        foreach (var on in new[] { true, true, false, true, false })
        {
            Assert.Null(await packages.SyncAsync(() => false, flocks: on));

            Assert.Equal((15, on), packages.Mounted);
            Holds(15, on);
        }

        // moved: nothing is downloaded or built again
        Assert.DoesNotContain(server.Asked, p => p.StartsWith("/content/files/"));
        Assert.Equal(untouched, File.GetLastWriteTimeUtc(Path.Combine(Folder, "community_v15.arc")));
        Assert.Empty(Retired());
    }

    [Theory]
    [InlineData(true)]  // mounted, and now switched off
    [InlineData(false)]  // outside, and now switched on
    public async Task TheAddOnsPackageIsNotMovedWhileAGameRuns(bool on)
    {
        PublishAddOn(15);
        var packages = Packages();
        Assert.Null(await packages.SyncAsync(() => false, flocks: on));

        Assert.Equal("a game runs", await packages.SyncAsync(() => true, flocks: !on));

        Assert.Equal(0, packages.Mounted.Version);
        Holds(15, on);
    }

    [Fact]
    public async Task AGameThatStartsDuringTheSyncKeepsTheAddOnsPackageOutside()
    {
        PublishAddOn(15);
        var packages = Packages();
        Assert.Null(await packages.SyncAsync(() => false));
        var asked = 0;

        Assert.Null(await packages.SyncAsync(() => ++asked > 1, flocks: true));  // the folder is in step: the second question is the one before the move

        Assert.Equal((15, false), packages.Mounted);
        Holds(15, on: false);
    }

    [Theory]
    [InlineData("left mounted")]  // ended before the package was moved out, and the switch is off now
    [InlineData("package half there")]
    [InlineData("between the renames of the swap")]
    [InlineData("record cut short")]
    public async Task AStartThatEndedBetweenTheStepsIsHealedByTheNextOne(string left)
    {
        PublishAddOn(15);
        var packages = Packages();
        Assert.Null(await packages.SyncAsync(() => false, flocks: true));
        switch (left)
        {
            case "package half there": Directory.Move(Mounted, Parked); File.Delete(Path.Combine(Parked, "flocks.tab")); break;
            case "between the renames of the swap": Directory.Move(Folder, Folder + ".old-0123abcd"); break;
            case "record cut short": File.WriteAllText(Folder + ".list", "{\"pack"); break;
        }
        var on = left != "left mounted";

        Assert.Null(await packages.SyncAsync(() => false, flocks: on));

        Assert.Equal((15, on), packages.Mounted);
        Holds(15, on);
        Assert.Empty(Retired());
        // and the record of what the folder holds is whole again: without the server's list it is known and the switch is followed
        server.Bodies.Clear();
        Assert.Null(await packages.SyncAsync(() => false, flocks: on));
        Assert.Equal((15, on), packages.Mounted);
    }

    [Fact]
    public async Task AListWithoutTheAddOnsPackageMountsNoneAndDropsTheOneOfAnEarlierList()
    {
        PublishAddOn(15);
        var packages = Packages();
        Assert.Null(await packages.SyncAsync(() => false, flocks: true));
        PublishAddOn(14, flocks: false);

        Assert.Null(await packages.SyncAsync(() => false, flocks: true));

        Assert.Equal((14, false), packages.Mounted);
        Assert.Equal(CommunityFiles(14), Names());
        Assert.False(Directory.Exists(Mounted));
        Assert.False(Directory.Exists(Parked));
    }

    // a start that cannot bring the folder to the server's list still moves the package by the switch, and says the version of the files that are there
    [Theory]
    [InlineData("/content/list")]  // the server is not reached
    [InlineData("/content/files/community_v16.arc")]  // an update that fails
    public async Task AFailedSyncStillFollowsTheSwitchAndSaysTheVersionThatIsInTheFolder(string broken)
    {
        PublishAddOn(15);
        var packages = Packages();
        Assert.Null(await packages.SyncAsync(() => false, flocks: true));
        PublishAddOn(16);
        server.Status[broken] = HttpStatusCode.InternalServerError;

        Assert.NotNull(await packages.SyncAsync(() => false));
        Assert.Equal((15, false), packages.Mounted);
        Holds(15, on: false);

        Assert.NotNull(await packages.SyncAsync(() => false, flocks: true));
        Assert.Equal((15, true), packages.Mounted);
        Holds(15, on: true);
    }

    [Fact]
    public async Task AnAddOnsPackageThatCannotBeFetchedStaysOffAndTheRestIsUpdated()
    {
        PublishAddOn(15);
        server.Status["/content/files/flocks.arc"] = HttpStatusCode.InternalServerError;
        var packages = Packages();

        Assert.NotNull(await packages.SyncAsync(() => false, flocks: true));

        Assert.Equal((15, false), packages.Mounted);
        Assert.Equal(CommunityFiles(15), Names());
        Assert.False(Directory.Exists(Mounted));
    }

    [Fact]
    public async Task TheVersionIsOnlyThatOfFilesSeenInTheFolder()
    {
        var packages = Packages();
        Old("community_v15.arc", "from nowhere");
        Assert.Null(await packages.SyncAsync(() => false));  // no list published
        Assert.Equal(0, packages.Mounted.Version);

        PublishAddOn(15);
        Assert.Null(await packages.SyncAsync(() => false));
        server.Bodies.Clear();
        Assert.Null(await packages.SyncAsync(() => false));  // the list is gone: the folder stays, and what it holds is known
        Assert.Equal(15, packages.Mounted.Version);

        File.WriteAllBytes(Path.Combine(Folder, "community_v15.arc"), [9, 9]);
        Assert.Null(await packages.SyncAsync(() => false));
        Assert.Equal(0, packages.Mounted.Version);
    }

    [Fact]
    public void TheKeyIsABase64PublicKeyAndNothingElse()
    {
        Assert.NotNull(ContentPackages.ParseKey(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));
        Assert.Null(ContentPackages.ParseKey("not base64!"));
        Assert.Null(ContentPackages.ParseKey(Convert.ToBase64String([1, 2, 3])));
        Assert.Null(ContentPackages.ParseKey(null));
    }

    // a private key pasted by mistake, another curve, or bytes after the key are no content key
    [Fact]
    public void OnlyAWholeP256PublicKeyIsAContentKey()
    {
        var spki = key.ExportSubjectPublicKeyInfo();
        Assert.Equal(91, spki.Length);
        Assert.Null(ContentPackages.ParseKey(Convert.ToBase64String([.. spki, 0])));
        Assert.Null(ContentPackages.ParseKey(Convert.ToBase64String(key.ExportPkcs8PrivateKey())));
        Assert.Null(ContentPackages.ParseKey(Convert.ToBase64String(key.ExportECPrivateKey())));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Null(ContentPackages.ParseKey(Convert.ToBase64String(other.ExportSubjectPublicKeyInfo())));
    }
}
