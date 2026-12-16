using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The content packages: a launcher keeps its folder equal to the list the operator signed, and any failure leaves the folder as it was.</summary>
public sealed class ContentPackagesTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory().FullName;
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly LogLines log = new();
    readonly Server server = new();

    string Folder => Path.Combine(dir, "content");

    public void Dispose() { Directory.Delete(dir, true); key.Dispose(); }

    /// <summary>A server by path; a path it does not know is 404. <c>Status</c> answers a path with an error, <c>Hang</c> never answers it, <c>StallAfter</c> sends that many bytes of a file and then stops; a file is served with Range as a real server does unless <c>IgnoreRange</c>.</summary>
    sealed class Server : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Bodies { get; } = [];
        public Dictionary<string, HttpStatusCode> Status { get; } = [];
        public HashSet<string> Hang { get; } = [];
        public Dictionary<string, int> StallAfter { get; } = [];
        public bool IgnoreRange { get; set; }
        public List<string> Asked { get; } = [];
        public List<string?> Ranges { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Asked.Add(path);
            Ranges.Add(request.Headers.Range?.ToString());
            if (Hang.Contains(path)) await Task.Delay(Timeout.Infinite, ct);
            if (Status.TryGetValue(path, out var status)) return new HttpResponseMessage(status);
            if (!Bodies.TryGetValue(path, out var body)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var from = !IgnoreRange && request.Headers.Range?.Ranges.First().From is { } f ? (int)f : 0;
            var sent = body[from..];
            HttpContent content = StallAfter.TryGetValue(path, out var stall)
                ? new StreamContent(new Stalling(sent[..Math.Min(stall, sent.Length)]))
                : new ByteArrayContent(sent);
            var answer = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = content };
            if (from > 0) answer.Content.Headers.ContentRange = new(from, body.Length - 1, body.Length);
            return answer;
        }
    }

    /// <summary>Gives its bytes and then waits until cancelled.</summary>
    sealed class Stalling(byte[] bytes) : Stream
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
                var n = Math.Min(buffer.Length, bytes.Length - at);
                bytes.AsMemory(at, n).CopyTo(buffer);
                at += n;
                return n;
            }
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    ContentPackages Packages(TimeSpan? within = null) => new(Folder, ECDsa.Create(key.ExportParameters(false)), new HttpClient(server) { BaseAddress = new Uri("https://server.test") }, log, within);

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

    string[] Names() => Directory.Exists(Folder) ? [.. Directory.GetFiles(Folder).Select(p => Path.GetFileName(p)).Order()] : [];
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

    [Fact]
    public async Task AFileThatCannotBeRemovedIsLoggedAsItsOwnCaseAndTheNewFilesStayInPlace()
    {
        Old("held.arc", "x");
        Old("other.arc", "x");
        Publish(new() { ["pack_v1.arc"] = [1] });
        using var held = new FileStream(Path.Combine(Folder, "held.arc"), FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["held.arc", "pack_v1.arc"], Names());  // the other one went all the same
        Assert.Contains(log.Seen, l => l.StartsWith("The content folder keeps held.arc: could not remove it"));
        Assert.DoesNotContain(log.Seen, l => l.StartsWith("The content packages were not updated"));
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
        Assert.Contains(log.Seen, l => l.StartsWith("The content packages were not updated, the old files stay and the game starts"));
    }

    [Fact]
    public async Task AFileThatDoesNotMatchTheListKeepsEveryOldFileAndDeletesItsOwnPart()
    {
        Old("pack_v1.arc", "old"); Old("pack_v1.tab", "old");
        Publish(new() { ["pack_v2.arc"] = [1, 2, 3], ["pack_v2.tab"] = [4, 5] }, served: new() { ["pack_v2.arc"] = [1, 2, 3], ["pack_v2.tab"] = [4, 6] });  // the second file's hash is wrong

        var why = await Packages().SyncAsync(() => false);

        Assert.Contains("pack_v2.tab", why!);
        // the first one that was good is not put in place either (a pair is never half new): it waits as a finished part, the wrong one is gone
        Assert.Equal(["pack_v1.arc", "pack_v1.tab", "pack_v2.arc.part"], Names());
        Assert.Equal("old", Text("pack_v1.tab"));

        server.Bodies["/content/files/pack_v2.tab"] = [4, 5];  // the server is mended: the finished part is used, not downloaded again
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
        Assert.Contains(log.Seen, l => l.StartsWith("The content packages were not updated, the old files stay and the game starts"));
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
    public async Task TheTimeLimitStopsAHungServerAndTheOldFilesStay()
    {
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = [1, 2, 3] });
        server.Hang.Add("/content/files/pack_v2.arc");

        Assert.Equal("it took too long", await Packages(TimeSpan.FromMilliseconds(150)).SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
    }

    [Fact]
    public async Task ADownloadCutShortByTheTimeLimitIsResumedAtTheNextStartWithARangeRequest()
    {
        var body = Bytes(300_000);
        Old("pack_v1.arc", "old");
        Publish(new() { ["pack_v2.arc"] = body });
        server.StallAfter["/content/files/pack_v2.arc"] = 100_000;

        Assert.Equal("it took too long", await Packages(TimeSpan.FromSeconds(2)).SyncAsync(() => false));
        Assert.Equal(["pack_v1.arc", "pack_v2.arc.part"], Names());  // the old file stays, the cut-short part is kept
        Assert.Equal(100_000, new FileInfo(Path.Combine(Folder, "pack_v2.arc.part")).Length);

        server.StallAfter.Clear();
        server.Ranges.Clear();
        Assert.Null(await Packages().SyncAsync(() => false));

        Assert.Equal(["bytes=100000-"], server.Ranges.Skip(2));  // the list and its signature came first
        Assert.Equal(["pack_v2.arc"], Names());
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
    }

    [Fact]
    public async Task AServerThatIgnoresRangeStartsTheFileOverAndAWrongPartIsDeletedWhenTheHashFails()
    {
        var body = Bytes(50_000);
        Publish(new() { ["pack_v2.arc"] = body });
        server.IgnoreRange = true;
        OldBytes("pack_v2.arc.part", body[..20_000]);

        Assert.Null(await Packages().SyncAsync(() => false));
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));

        // a part that is not the start of the file: the whole file ends with the wrong hash, the part goes, the next start downloads it clean
        File.Delete(Path.Combine(Folder, "pack_v2.arc"));
        server.IgnoreRange = false;
        OldBytes("pack_v2.arc.part", Bytes(20_000).Select(b => (byte)~b).ToArray());
        Assert.Contains("does not match", await Packages().SyncAsync(() => false));
        Assert.Empty(Names());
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

    [Fact]
    public void TheKeyIsABase64PublicKeyAndNothingElse()
    {
        Assert.NotNull(ContentPackages.ParseKey(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));
        Assert.Null(ContentPackages.ParseKey("not base64!"));
        Assert.Null(ContentPackages.ParseKey(Convert.ToBase64String([1, 2, 3])));
        Assert.Null(ContentPackages.ParseKey(null));
    }
}
