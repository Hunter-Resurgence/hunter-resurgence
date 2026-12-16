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

    /// <summary>A server by path; a path it does not know is 404.</summary>
    sealed class Server : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Bodies { get; } = [];
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Bodies.TryGetValue(request.RequestUri.AbsolutePath, out var body) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) } : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    ContentPackages Packages() => new(Folder, ECDsa.Create(key.ExportParameters(false)), new HttpClient(server) { BaseAddress = new Uri("https://server.test") }, log);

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

    void Old(string name, string text)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, name), text);
    }

    string[] Names() => Directory.Exists(Folder) ? [.. Directory.GetFiles(Folder).Select(p => Path.GetFileName(p)).Order()] : [];
    string Text(string name) => File.ReadAllText(Path.Combine(Folder, name));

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
    public async Task AFileThatDoesNotMatchTheListKeepsEveryOldFileAndLeavesNoTemporaryFile()
    {
        Old("pack_v1.arc", "old"); Old("pack_v1.tab", "old");
        Publish(new() { ["pack_v2.arc"] = [1, 2, 3], ["pack_v2.tab"] = [4, 5] }, served: new() { ["pack_v2.arc"] = [1, 2, 3], ["pack_v2.tab"] = [4, 6] });  // the second file's hash is wrong

        var why = await Packages().SyncAsync(() => false);

        Assert.Contains("pack_v2.tab", why!);
        Assert.Equal(["pack_v1.arc", "pack_v1.tab"], Names());  // the first one that was good is not put in place either: a pair is never half new
        Assert.Equal("old", Text("pack_v1.tab"));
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

    [Theory]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"..\\x.arc","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.exe","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}"},{"name":"X.ARC","size":1,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1,"sha256":"nothex"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":0,"sha256":"{0}"}]}]}""")]
    [InlineData("""{"packages":[{"name":"p","version":1,"files":[{"name":"x.arc","size":1,"sha256":"{0}"}]},{"name":"P","version":2,"files":[{"name":"y.arc","size":1,"sha256":"{0}"}]}]}""")]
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
