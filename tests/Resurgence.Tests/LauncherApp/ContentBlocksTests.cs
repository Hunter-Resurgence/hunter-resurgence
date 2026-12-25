using System.Net;
using System.Security.Cryptography;

namespace Resurgence.Tests.LauncherApp;

/// <summary>Downloading only what changed: a new archive is built from the blocks the PC has and the ranges it lacks, and whatever is wrong with that ends in the whole file.</summary>
public sealed partial class ContentPackagesTests
{
    const int Block = 2048;
    const string Arc = "/content/files/pack_v2.arc", Blocks = "/content/files/pack_v2.blocks";

    /// <summary>An archive of whole blocks, each told by its number (the same number, the same bytes).</summary>
    static byte[] Data(params IEnumerable<int> ids) => [.. ids.SelectMany(id => { var b = new byte[Block]; new Random(id).NextBytes(b); return b; })];

    /// <summary>The block list the operator puts beside an archive.</summary>
    static byte[] BlockList(byte[] file) => [.. file.Chunk(Block).SelectMany(b => SHA256.HashData(b)[..8])];

    /// <summary>Publishes <paramref name="next"/> as pack_v2.arc with its block list, beside an old pack_v1.arc of <paramref name="old"/> in the folder.</summary>
    void Delta(byte[] old, byte[] next, byte[]? list = null)
    {
        OldBytes("pack_v1.arc", old);
        Publish(new() { ["pack_v2.arc"] = next });
        server.Bodies[Blocks] = list ?? BlockList(next);
    }

    /// <summary>The ranges asked of the archive, in order (null: the whole file).</summary>
    List<string?> ArcRanges() => [.. server.Asked.Zip(server.Ranges).Where(p => p.First == Arc).Select(p => p.Second)];

    static string Range(int fromBlock, int toBlock) => $"bytes={fromBlock * Block}-{toBlock * Block - 1}";

    async Task Built(byte[] next, Action<long, long>? progress = null)
    {
        Assert.Null(await Packages().SyncAsync(() => false, progress));
        Assert.Equal(["pack_v2.arc"], Names());
        Assert.Equal(next, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public async Task OnlyTheBlocksThePcLacksAreDownloadedAndProgressCountsThem()
    {
        // 100 blocks; the new file changes one, inserts two, moves the rest along, repeats a block and ends in a short one
        var old = Data(Enumerable.Range(0, 100));
        var next = (byte[])[.. Data(Enumerable.Range(0, 10)), .. Data(500), .. Data(Enumerable.Range(11, 49)), .. Data(501, 502), .. Data(Enumerable.Range(60, 40)), .. Data(5, 5, 5), 1, 2, 3];
        Delta(old, next);
        var seen = new List<(long Done, long Total)>();

        await Built(next, (done, total) => seen.Add((done, total)));

        Assert.Equal([Range(10, 11), Range(60, 62), $"bytes={105 * Block}-{next.Length - 1}"], ArcRanges());
        long fetched = 3 * Block + 3;
        Assert.Equal((0, fetched), seen[0]);
        Assert.Equal((fetched, fetched), seen[^1]);
        Assert.Contains(log.Seen, l => l.StartsWith("pack_v2.arc: copied ") && l.Contains(" from this PC, downloaded "));
    }

    [Fact]
    public async Task BlocksComeFromEveryOldArchiveStillThere()
    {
        OldBytes("pack_v0.arc", Data(1, 2, 3));
        var next = Data(1, 2, 3, 4, 5, 6, 90);
        Delta(Data(4, 5, 6), next);

        await Built(next);

        Assert.Equal([Range(6, 7)], ArcRanges());
    }

    [Fact]
    public async Task ADamagedFileOfTheSameNameOnlyCostsItsDamagedBlocks()
    {
        var next = Data(Enumerable.Range(0, 50));
        var damaged = (byte[])next.Clone();
        damaged[20 * Block + 7] ^= 1;
        OldBytes("pack_v2.arc", damaged);
        Publish(new() { ["pack_v2.arc"] = next });
        server.Bodies[Blocks] = BlockList(next);

        await Built(next);

        Assert.Equal([Range(20, 21)], ArcRanges());
    }

    [Fact]
    public async Task MissingRunsThatLieCloseAreOneRequest()
    {
        var old = Data(Enumerable.Range(0, 200));
        // 32 blocks between two missing ones are joined, 33 are not
        var next = Data(Enumerable.Range(0, 200).Select(i => i is 10 or 43 or 77 ? 1000 + i : i));
        Delta(old, next);

        await Built(next);

        Assert.Equal([Range(10, 44), Range(77, 78)], ArcRanges());
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(201, true)]
    public async Task WithTooManyRangesTheWholeFileIsDownloaded(int ranges, bool whole)
    {
        // every 34th block is missing: one range each
        var next = Data(Enumerable.Range(0, ranges * 34).Select(i => i % 34 == 0 ? 100_000 + i : 1));
        Delta(Data(1), next);

        await Built(next);

        Assert.Equal(whole ? [null] : ArcRanges(), ArcRanges());
        Assert.Equal(whole ? 1 : ranges, ArcRanges().Count);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("an error")]
    [InlineData("too short")]
    [InlineData("too long")]
    [InlineData("of another file")]
    [InlineData("nothing of it here")]
    public async Task WithoutAUsableBlockListTheWholeFileIsDownloadedWithoutAFailure(string fault)
    {
        var next = Data(1, 2, 3, 4);
        Delta(Data(1, 2, 3, 9), next);
        var list = server.Bodies[Blocks];
        if (fault == "none") server.Bodies.Remove(Blocks);
        else if (fault == "an error") server.Status[Blocks] = HttpStatusCode.InternalServerError;
        else server.Bodies[Blocks] = fault switch
        {
            "too short" => list[..^1],
            "too long" => [.. list, 0],
            "of another file" => BlockList(Data(9, 9, 9, 4)),  // says the old file holds what it does not
            _ => BlockList(Data(5, 6, 7, 8)),
        };

        await Built(next);

        Assert.Null(ArcRanges()[^1]);
    }

    [Theory]
    [InlineData("ignores Range")]
    [InlineData("answers another range")]
    [InlineData("has another file by the second range")]
    public async Task ARangeNotAnsweredAsAskedEndsInTheWholeFile(string fault)
    {
        var old = Data(Enumerable.Range(0, 100));
        var next = Data(Enumerable.Range(0, 100).Select(i => i is 1 or 90 ? 1000 + i : i));
        Delta(old, next);
        if (fault == "ignores Range") server.IgnoreRange = true;
        else if (fault == "answers another range") server.RangeShift = 1;
        else
        {
            server.Modified = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            server.OnAsk = path => { if (path == Arc && ArcRanges().Count == 1) server.Modified = server.Modified!.Value.AddDays(1); };
        }
        var seen = new List<(long Done, long Total)>();

        await Built(next, (done, total) => seen.Add((done, total)));

        Assert.Null(ArcRanges()[^1]);
        Assert.Equal((next.Length, next.Length), seen[^1]);
    }

    [Fact]
    public async Task ABuildCutShortGoesOnAtTheNextStartWithOnlyWhatIsStillMissing()
    {
        var old = Data(Enumerable.Range(0, 100));
        var next = Data(Enumerable.Range(0, 100).Select(i => i is >= 40 and < 50 or 90 ? 1000 + i : i));
        Delta(old, next);
        server.StallAfter[Arc] = 43 * Block + 100;

        Assert.Contains("no data for", await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));
        Assert.Equal(["pack_v1.arc"], Names());  // the old file stays
        Assert.Equal(next[..(43 * Block + 100)], File.ReadAllBytes(Path.Combine(Staging, "pack_v2.arc.part")));

        server.StallAfter.Clear();
        server.Asked.Clear();
        server.Ranges.Clear();
        var seen = new List<(long Done, long Total)>();
        await Built(next, (done, total) => seen.Add((done, total)));

        Assert.Equal([Range(43, 50), Range(90, 91)], ArcRanges());
        Assert.Equal((3 * Block, 11 * Block), seen[0]);
        Assert.Equal((11 * Block, 11 * Block), seen[^1]);
    }

    [Fact]
    public async Task APartOfAnUpdateThatWasNeverFinishedIsASourceAndGoesAfterwards()
    {
        var next = Data(1, 2, 3, 4, 5);
        Delta(Data(1), next);
        Directory.CreateDirectory(Staging);
        File.WriteAllBytes(Path.Combine(Staging, "pack_v1b.arc.part"), Data(2, 3, 4));

        await Built(next);

        Assert.Equal([Range(4, 5)], ArcRanges());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task AnOldFileThatIsEmptyOrSmallerThanABlockGivesNothing(int length)
    {
        var next = Data(1, 2);
        Delta(new byte[length], next);

        await Built(next);

        Assert.Equal([null], ArcRanges());
    }

    [Fact]
    public async Task AFileSmallerThanABlockThatIsAlreadyHereUnderAnotherNameIsNotDownloaded()
    {
        byte[] small = [1, 2, 3];
        Delta(small, small);

        await Built(small);

        Assert.Empty(ArcRanges());
    }

    [Fact]
    public async Task ADriveWithoutRoomForTheNewSetIsSaidBeforeAnythingIsDownloaded()
    {
        var next = Data(1, 2, 3, 4);
        Delta(Data(1), next);
        var packages = Packages();
        packages.FreeSpace = _ => next.Length - 1;

        Assert.Contains("not enough free space", await packages.SyncAsync(() => false));

        Assert.Equal(["pack_v1.arc"], Names());
        Assert.DoesNotContain(server.Asked, p => p.StartsWith("/content/files/"));
        packages.FreeSpace = _ => next.Length;
        Assert.Null(await packages.SyncAsync(() => false));
        Assert.Equal(["pack_v2.arc"], Names());
    }

    [Theory]
    [InlineData("never answers")]
    [InlineData("trickles")]
    public async Task ABlockListThatDoesNotArriveInTimeIsAskedOnceAndTheWholeFileIsDownloaded(string fault)
    {
        var next = Data(1, 2, 3, 4);
        Delta(Data(1, 2, 3, 9), next);
        if (fault == "never answers") server.Hang.Add(Blocks);
        else server.Drip[Blocks] = (1, TimeSpan.FromMilliseconds(400));  // never quiet for the stall limit, and 13 s in all

        Assert.Null(await Packages(TimeSpan.FromSeconds(1)).SyncAsync(() => false));

        Assert.Equal(next, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
        Assert.Single(server.Asked, Blocks);
        Assert.Equal([null], ArcRanges());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 4)]  // may pass: only after the attempts
    public async Task ARefusedRangeEndsInTheWholeFile(HttpStatusCode status, int asked)
    {
        var next = Data(1, 2, 3, 4);
        Delta(Data(1, 2, 3, 9), next);
        server.RangeStatus = status;

        Assert.Null(await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));

        Assert.Equal([.. Enumerable.Repeat(Range(3, 4), asked), null], ArcRanges());
        Assert.Equal(next, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
    }

    [Fact]
    public async Task AnOldFileThatChangesDuringTheBuildEndsInTheWholeFile()
    {
        var next = Data(4, 1, 2);
        OldBytes("pack_v0.arc", Data(1));
        Delta(Data(2), next);
        // while the first range is asked for, one old file gets other bytes and the other is cut off
        server.OnAsk = path =>
        {
            if (path != Arc || ArcRanges().Count != 0) return;
            File.WriteAllBytes(Path.Combine(Folder, "pack_v0.arc"), Data(9));
            File.WriteAllBytes(Path.Combine(Folder, "pack_v1.arc"), []);
        };

        await Built(next);

        Assert.Equal([Range(0, 1), null], ArcRanges());
    }

    [Fact]
    public async Task ADroppedConnectionOnTheBlockListIsAskedOnceMore()
    {
        var next = Data(1, 2, 3, 4);
        Delta(Data(1, 2, 3, 9), next);
        var asked = 0;
        server.OnAsk = path => { if (path == Blocks && ++asked == 1) throw new HttpRequestException("reset"); };

        await Built(next);

        Assert.Equal([Range(3, 4)], ArcRanges());
    }

    [Fact]
    public async Task OnePassingErrorOnABuildsRangeCostsNothing()
    {
        var next = Data(1, 2, 3, 4);
        Delta(Data(1, 2, 3, 9), next);
        server.OnAsk = path => server.RangeStatus = path == Arc && ArcRanges().Count == 0 ? HttpStatusCode.ServiceUnavailable : null;

        Assert.Null(await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));

        Assert.Equal([Range(3, 4), Range(3, 4)], ArcRanges());
        Assert.False(File.Exists(Folder + ".whole"));
    }

    [Fact]
    public async Task OnePassingErrorOnAResumeKeepsWhatIsLoaded()
    {
        var body = Data(Enumerable.Range(0, 100));
        Publish(new() { ["pack_v2.arc"] = body });
        server.StallAfter[Arc] = 40 * Block;
        // the first answer stops after 40 blocks, the resume gets one 503
        server.OnAsk = path =>
        {
            if (path != Arc) return;
            var before = server.Asked.Count(p => p == Arc) - 1;
            if (before > 0) server.StallAfter.Clear();
            server.RangeStatus = before == 1 ? HttpStatusCode.ServiceUnavailable : null;
        };

        Assert.Null(await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));

        Assert.Equal([null, $"bytes={40 * Block}-", $"bytes={40 * Block}-"], ArcRanges());
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(Folder, "pack_v2.arc")));
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("never delivers")]
    [InlineData("wrong list")]
    public async Task AfterARecipeThatFailedTheNextStartResumesTheWholeFile(string fault)
    {
        var old = Data(Enumerable.Range(0, 100));
        var next = Data(Enumerable.Range(0, 100).Select(i => i is >= 50 and < 60 ? 1000 + i : i));
        Delta(old, next, fault == "wrong list" ? BlockList(Data(Enumerable.Range(0, 100).Select(i => i == 0 ? 5000 : i))) : null);  // blocks 50 to 59 are said to be the old ones
        const int got = 40 * Block;
        if (fault == "refused") server.RangeStatus = HttpStatusCode.Forbidden;
        // the whole file stops after 40 blocks; the ranges of the recipe are answered (wrong list), refused or never deliver
        var whole = false;
        server.OnAsk = path =>
        {
            if (path != Arc) return;
            server.StallAfter.Clear();
            whole = server.Ranges.Count > 0 && server.Asked.Count(p => p == Arc) > (fault == "never delivers" ? 4 : 1);
            if (whole) server.StallAfter[Arc] = got;
            else if (fault == "never delivers") server.StallAfter[Arc] = 0;
        };

        Assert.Contains("no data for", await Packages(TimeSpan.FromMilliseconds(500)).SyncAsync(() => false));
        server.OnAsk = null;
        server.StallAfter.Clear();
        server.RangeStatus = null;
        server.Asked.Clear();
        server.Ranges.Clear();

        await Built(next);

        Assert.DoesNotContain(Blocks, server.Asked);
        Assert.Equal([$"bytes={got}-"], ArcRanges());
        Assert.Equal(Sha(next).ToUpperInvariant(), File.ReadAllText(Folder + ".whole").ToUpperInvariant());  // kept while the list names the file
    }
}
