using System.Security.Cryptography;

namespace Resurgence.Server.Tests;

/// <summary>What every <see cref="IBackupStore"/> does the same way. A backend adds one subclass that returns its store from <see cref="Create"/> (a fresh, empty store per test) and says how its bucket gets a lock rule (<see cref="Lock"/>).</summary>
public abstract class BackupStoreContract : IDisposable
{
    protected abstract IBackupStore Create();

    /// <summary>From now on the bucket refuses a delete, as a bucket with a lock rule does.</summary>
    protected abstract void Lock();

    IBackupStore? made;
    protected IBackupStore Store => made ??= Create();

    readonly string tmp = Directory.CreateTempSubdirectory("backup-contract").FullName;
    int files;

    public void Dispose() => Fixtures.DeleteDir(tmp);

    const string Key = "backups/state-20261215-031500.db";
    static readonly byte[] A = [1, 2, 3], B = [4, 5, 6, 7];

    string File(byte[] bytes)
    {
        var path = Path.Combine(tmp, $"f{files++}");
        System.IO.File.WriteAllBytes(path, bytes);
        return path;
    }

    static string Md5(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));

    string NewPath() => Path.Combine(tmp, $"out{files++}");

    [Fact]
    public void PutThenStatGivesTheLengthAndTheMd5()
    {
        Assert.True(Store.Put(Key, File(A), Md5(A)));
        var info = Store.Stat(Key)!;
        Assert.Equal(Key, info.Key);
        Assert.Equal(3, info.Length);
        Assert.Equal(Md5(A), info.Md5);
        Assert.Equal(DateTimeKind.Utc, info.ModifiedUtc.Kind);
        Assert.InRange(info.ModifiedUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
    }

    [Fact]
    public void GetWritesTheBytesToANewFile()
    {
        Store.Put(Key, File(A), Md5(A));
        var to = NewPath();
        Store.Get(Key, to);
        Assert.Equal(A, System.IO.File.ReadAllBytes(to));
    }

    [Fact]
    public void GetRefusesAFileThatExistsAndKeepsIt()
    {
        Store.Put(Key, File(A), Md5(A));
        var to = File(B);
        Assert.IsAssignableFrom<IOException>(Record.Exception(() => Store.Get(Key, to)));
        Assert.Equal(B, System.IO.File.ReadAllBytes(to));
    }

    [Fact]
    public void ASecondPutOfTheSameKeyIsFalseAndChangesNothing()
    {
        Assert.True(Store.Put(Key, File(A), Md5(A)));
        var before = Store.Stat(Key)!;
        Assert.False(Store.Put(Key, File(B), Md5(B)));
        Assert.Equal(before, Store.Stat(Key));
        var to = NewPath();
        Store.Get(Key, to);
        Assert.Equal(A, System.IO.File.ReadAllBytes(to));
        Assert.Single(Store.List());
    }

    [Fact]
    public void AMd5ThatIsNotTheFilesIsRefusedAndNothingIsStored()
    {
        Assert.IsType<R2Exception>(Record.Exception(() => Store.Put(Key, File(A), Md5(B))));
        Assert.Null(Store.Stat(Key));
    }

    [Fact]
    public void AMissingKeyIsNullAndItsGetThrowsAndLeavesNoFile()
    {
        Assert.Null(Store.Stat(Key));
        var to = NewPath();
        Assert.IsType<R2Exception>(Record.Exception(() => Store.Get(Key, to)));
        Assert.False(System.IO.File.Exists(to));
        Assert.Empty(Store.List());
    }

    [Fact]
    public void ListIsSortedByKeyAndFiltersByPrefix()
    {
        foreach (var key in new[] { "backups/state-20261216-000000.db", "backups/check-20261215-000000-aa.txt", "backups/state-20261215-000000.db" })
            Store.Put(key, File(A), Md5(A));
        var all = Store.List();
        Assert.Equal(["backups/check-20261215-000000-aa.txt", "backups/state-20261215-000000.db", "backups/state-20261216-000000.db"], all.Select(o => o.Key));
        Assert.All(all, o =>
        {
            Assert.Equal(3, o.Length);
            Assert.Equal(Md5(A), o.Md5);
            Assert.Equal(DateTimeKind.Utc, o.ModifiedUtc.Kind);
        });
        Assert.Equal(["backups/state-20261215-000000.db", "backups/state-20261216-000000.db"], Store.List("backups/state-").Select(o => o.Key));
        Assert.Equal(["backups/state-20261216-000000.db"], Store.List("backups/state-20261216").Select(o => o.Key));
        Assert.Empty(Store.List("backups/none"));
    }

    [Fact]
    public void DeleteIsAcceptedUnlockedAndRefusedWithTheLockAndKeepsTheObject()
    {
        Store.Put(Key, File(A), Md5(A));
        Lock();
        Assert.False(Store.Delete(Key));
        Assert.Equal(3, Store.Stat(Key)!.Length);
    }

    [Fact]
    public void APutOfAnExistingKeyIsFalseAndKeepsTheObjectWithOrWithoutTheLock()
    {
        Store.Put(Key, File(A), Md5(A));
        Assert.False(Store.Put(Key, File(B), Md5(B)));
        Lock();
        Assert.False(Store.Put(Key, File(B), Md5(B)));
        Assert.Equal(Md5(A), Store.Stat(Key)!.Md5);
        Assert.True(Store.Put(Key + ".new", File(B), Md5(B)));  // a lock never refuses a new key
    }

    [Fact]
    public void DeleteRemovesTheObjectWhenTheBucketAllowsIt()
    {
        Store.Put(Key, File(A), Md5(A));
        Assert.True(Store.Delete(Key));
        Assert.Null(Store.Stat(Key));
    }

    public static TheoryData<string> BadKeys() => new()
    {
        "", "state.db", "photos/7/a.jpg", "/backups/a.db", "Backups/a.db", "backups", "backups/",
        "backups/../state.db", "backups/a..db", "backups\\a.db", "backups/a\\b.db", "backups/c:a.db", "backups/a:b",
        "backups/" + new string('a', 193),  // 201 characters
    };

    [Theory]
    [MemberData(nameof(BadKeys))]
    public void ABadKeyIsRefusedByEveryMethodAndStoresNothing(string key)
    {
        var file = File(A);
        Assert.Throws<ArgumentException>(() => Store.Put(key, file, Md5(A)));
        Assert.Throws<ArgumentException>(() => Store.Stat(key));
        Assert.Throws<ArgumentException>(() => Store.Get(key, NewPath()));
        Assert.Throws<ArgumentException>(() => Store.Delete(key));
        Assert.Empty(Store.List());
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0123456789abcdef0123456789abcdez")]
    [InlineData("0123456789abcdef0123456789abcdef0")]
    public void AnMd5ThatIsNot32HexDigitsIsRefusedAndStoresNothing(string md5)
    {
        Assert.Throws<ArgumentException>(() => Store.Put(Key, File(A), md5));
        Assert.Null(Store.Stat(Key));
    }

    [Fact]
    public void AKeyOf200CharactersIsAccepted()
    {
        var key = "backups/" + new string('a', 192);
        Assert.Equal(200, key.Length);
        Assert.True(Store.Put(key, File(A), Md5(A)));
        Assert.Equal(3, Store.Stat(key)!.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("photos/")]
    [InlineData("backups")]
    [InlineData("backups/../")]
    [InlineData("backups\\")]
    [InlineData("backups/a:")]
    public void ABadPrefixIsRefused(string prefix) => Assert.Throws<ArgumentException>(() => Store.List(prefix));
}

public sealed class MemoryBackupStoreContract : BackupStoreContract
{
    protected override IBackupStore Create() => new MemoryBackupStore();

    protected override void Lock() => ((MemoryBackupStore)Store).Locked = true;
}

/// <summary>The same contract over a fake bucket that checks every request's signature.</summary>
public sealed class R2BackupStoreContract : BackupStoreContract
{
    readonly FakeR2 bucket = new();

    protected override IBackupStore Create() => FakeR2.BackupStore(bucket);

    protected override void Lock() => bucket.Locked = true;
}
