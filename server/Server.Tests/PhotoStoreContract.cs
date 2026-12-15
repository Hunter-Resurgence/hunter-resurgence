using System.Security.Cryptography;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>What every <see cref="IPhotoStore"/> does the same way. A backend adds one subclass that returns its store from <see cref="Create"/> (a fresh, empty store per test).</summary>
public abstract class PhotoStoreContract
{
    protected abstract IPhotoStore Create();

    IPhotoStore? made;
    protected IPhotoStore Store => made ??= Create();

    static readonly byte[] A = [1, 2, 3], B = [4, 5, 6, 7];

    [Fact]
    public void WriteThenReadAndStatRoundTrip()
    {
        Assert.True(Store.Write(7, "7-1-aaa.jpg", A));
        Assert.Equal(A, Store.Read(7, "7-1-aaa.jpg"));
        var info = Store.Stat(7, "7-1-aaa.jpg")!;
        Assert.Equal("7-1-aaa.jpg", info.Name);
        Assert.Equal(3, info.Length);
        Assert.Equal(DateTimeKind.Utc, info.ModifiedUtc.Kind);
        Assert.InRange(info.ModifiedUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        Assert.True(info.Md5 is null || info.Md5 == Convert.ToHexStringLower(MD5.HashData(A)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANameOf255BytesWritesAndReadsBack(bool overwrite)
    {
        var name = new string('k', 255 - ".jpg".Length) + ".jpg";
        Assert.True(Store.Write(7, name, A, overwrite));
        Assert.Equal(A, Store.Read(7, name));
        Assert.Equal([name], Store.List(7).Select(p => p.Name));
    }

    [Fact]
    public void OverwriteReplacesTheBytes()
    {
        Store.Write(7, "a.jpg", A);
        Assert.True(Store.Write(7, "a.jpg", B));
        Assert.Equal(B, Store.Read(7, "a.jpg"));
    }

    [Fact]
    public void WithoutOverwriteAnExistingNameKeepsItsBytes()
    {
        Store.Write(7, "a.jpg", A);
        Assert.False(Store.Write(7, "a.jpg", B, overwrite: false));
        Assert.Equal(A, Store.Read(7, "a.jpg"));
        Assert.True(Store.Write(7, "b.jpg", B, overwrite: false));
    }

    [Fact]
    public void TwoConcurrentWritesWithoutOverwriteHaveOneWinner()
    {
        for (var round = 0; round < 20; round++)
        {
            var name = $"r{round}.jpg";
            var store = Store;  // made here: the first touch inside the tasks would give each its own store
            using var go = new ManualResetEventSlim();
            var tasks = new[] { A, B }.Select(b => Task.Run(() => { go.Wait(); return store.Write(7, name, b, overwrite: false); })).ToArray();
            go.Set();
            Task.WaitAll(tasks);
            var winners = tasks.Where(t => t.Result).ToList();
            Assert.Single(winners);
            Assert.Equal(winners[0] == tasks[0] ? A : B, Store.Read(7, name));
        }
    }

    [Fact]
    public void AMissingNameIsNothing()
    {
        Assert.Null(Store.Stat(7, "no.jpg"));
        Assert.Null(Store.Read(7, "no.jpg"));
        Assert.False(Store.Delete(7, "no.jpg"));
        Assert.Empty(Store.List(7));
        Assert.Equal(0, Store.DeleteAccount(7));
    }

    [Fact]
    public void DeleteRemovesOnlyThatName()
    {
        Store.Write(7, "a.jpg", A);
        Store.Write(7, "b.jpg", B);
        Assert.True(Store.Delete(7, "a.jpg"));
        Assert.Null(Store.Read(7, "a.jpg"));
        Assert.False(Store.Delete(7, "a.jpg"));
        Assert.Equal(B, Store.Read(7, "b.jpg"));
    }

    [Fact]
    public void ListIsSortedByOrdinalNameAndFiltersByPrefix()
    {
        foreach (var n in new[] { "kills_b.html", "avatar-game-2.jpg", "Z.jpg", "avatar.jpg", "kills_a.html", "7-1-x.jpg" })
            Store.Write(7, n, A);
        Store.Write(8, "kills_other.html", B);

        var all = Store.List(7);
        Assert.Equal(["7-1-x.jpg", "Z.jpg", "avatar-game-2.jpg", "avatar.jpg", "kills_a.html", "kills_b.html"], all.Select(p => p.Name));
        Assert.All(all, p =>
        {
            Assert.Equal(3, p.Length);
            Assert.Equal(DateTimeKind.Utc, p.ModifiedUtc.Kind);
            Assert.InRange(p.ModifiedUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        });
        Assert.Equal(["kills_a.html", "kills_b.html"], Store.List(7, "kills_").Select(p => p.Name));
        Assert.Equal(["avatar-game-2.jpg"], Store.List(7, "avatar-game-").Select(p => p.Name));
        Assert.Empty(Store.List(7, "nothing"));
    }

    [Fact]
    public void DeleteAccountRemovesEveryNameAndLeavesOthers()
    {
        Store.Write(7, "a.jpg", A);
        Store.Write(7, "b.jpg", B);
        Store.Write(7, "kills_1.html", A);
        Store.Write(8, "a.jpg", B);

        Assert.Equal(3, Store.DeleteAccount(7));
        Assert.Empty(Store.List(7));
        Assert.Null(Store.Read(7, "a.jpg"));
        Assert.Equal(B, Store.Read(8, "a.jpg"));
        Assert.Equal([8L], Store.Accounts());
        Assert.Equal(0, Store.DeleteAccount(7));
    }

    [Fact]
    public void AccountsListsEveryAccountWithAPicture()
    {
        Assert.Empty(Store.Accounts());
        Store.Write(9, "a.jpg", A);
        Store.Write(1234567890123, "a.jpg", A);
        Assert.Equal([9L, 1234567890123], Store.Accounts().Order());
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b.jpg")]
    [InlineData("../b.jpg")]
    [InlineData("a\\b.jpg")]
    [InlineData("c:b.jpg")]
    [InlineData("a.tmp")]
    [InlineData("a.jpg.part")]
    [InlineData("%2E%2E")]  // the game host's path is not decoded
    [InlineData("a%2Fb.jpg")]
    [InlineData("a%.jpg")]
    public void ARefusedNameThrowsAndWritesNothing(string name) => AssertRefused(name);

    [Fact]
    public void ANameOver255BytesIsRefusedAndOneOfExactly255IsNot()
    {
        AssertRefused(new string('a', 256));
        AssertRefused(new string('a', 300) + ".jpg");
        AssertRefused(new string('é', 128));  // 128 characters, 256 UTF-8 bytes
        Assert.False(PhotoStores.ValidName(new string('é', 128)));
        Assert.True(PhotoStores.ValidName(new string('é', 127) + "a"));
        Assert.True(PhotoStores.ValidName(new string('a', 255)));
    }

    void AssertRefused(string name)
    {
        Assert.Throws<ArgumentException>(() => Store.Write(7, name, A));
        Assert.Throws<ArgumentException>(() => Store.Write(7, name, A, overwrite: false));
        Assert.Throws<ArgumentException>(() => Store.Read(7, name));
        Assert.Throws<ArgumentException>(() => Store.Stat(7, name));
        Assert.Throws<ArgumentException>(() => Store.Delete(7, name));
        Assert.Empty(Store.List(7));
        Assert.Empty(Store.Accounts());
    }
}

public sealed class MemoryPhotoStoreContract : PhotoStoreContract
{
    protected override IPhotoStore Create() => new MemoryPhotoStore();
}

public sealed class DiskPhotoStoreContract : PhotoStoreContract, IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("photos").FullName;

    protected override IPhotoStore Create() => new DiskPhotoStore(root);

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void ASuccessfulWriteLeavesNoTemporaryFile()
    {
        Store.Write(7, "a.jpg", [1]);
        Store.Write(7, "a.jpg", [2]);
        Store.Write(7, "a.jpg", [3], overwrite: false);  // refused: its temporary file goes too
        Store.Write(7, "b.jpg", [4], overwrite: false);
        Assert.Equal(["a.jpg", "b.jpg"], Directory.EnumerateFiles(Path.Combine(root, "7")).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void KeepsTheLayoutAndTheFilesModificationTime()
    {
        Store.Write(7, "a.jpg", [1, 2]);
        var path = Path.Combine(root, "7", "a.jpg");
        Assert.Equal([1, 2], File.ReadAllBytes(path));
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, at);
        Assert.Equal(at, Store.Stat(7, "a.jpg")!.ModifiedUtc);
        Assert.Equal(at, Store.List(7).Single().ModifiedUtc);
    }

    [Fact]
    public void ListSkipsTemporaryFilesAndAccountsOnlyNumericFolders()
    {
        Store.Write(7, "a.jpg", [1]);
        foreach (var n in new[] { "b.jpg.tmp", "c.jpg.part", "d.jpg.0123.tmp" })
            File.WriteAllBytes(Path.Combine(root, "7", n), [1]);
        Directory.CreateDirectory(Path.Combine(root, "notes"));
        Assert.Equal(["a.jpg"], Store.List(7).Select(p => p.Name));
        Assert.Equal([7L], Store.Accounts());
        Assert.Equal(1, Store.DeleteAccount(7));
        Assert.False(Directory.Exists(Path.Combine(root, "7")));
    }
}

public class StatePhotosTests : StateTestBase
{
    [Fact]
    public void AStateKeepsItsPicturesInThePhotosFolderOfItsData()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        Assert.True(state.Photos.Write(7, "a.jpg", [1]));
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(tmp, "photos", "7", "a.jpg")));
    }
}
