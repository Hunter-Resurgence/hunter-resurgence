namespace Resurgence.Server.Tests;

public class FallbackPhotoStoreTests
{
    static readonly byte[] A = [1, 2, 3], B = [4, 5, 6, 7];
    readonly MemoryPhotoStore primary = new(), legacy = new();
    readonly FallbackPhotoStore store;

    public FallbackPhotoStoreTests() => store = new(primary, legacy);

    [Fact]
    public void APrimaryHitNeverAsksTheLegacyStore()
    {
        primary.Write(7, "a.jpg", A);
        legacy.Write(7, "a.jpg", B);
        Assert.Equal(A, store.Read(7, "a.jpg"));
        Assert.Equal(3, store.Stat(7, "a.jpg")!.Length);
        Assert.Equal((0, 0), (legacy.Calls("Read"), legacy.Calls("Stat")));
    }

    [Fact]
    public void ALegacyHitIsServedWhenThePrimaryMisses()
    {
        legacy.Write(7, "a.jpg", B);
        Assert.Equal(B, store.Read(7, "a.jpg"));
        Assert.Equal(4, store.Stat(7, "a.jpg")!.Length);
    }

    [Fact]
    public void BothMissIsNothing()
    {
        Assert.Null(store.Read(7, "a.jpg"));
        Assert.Null(store.Stat(7, "a.jpg"));
        Assert.False(store.Delete(7, "a.jpg"));
        Assert.Empty(store.List(7));
        Assert.Equal(0, store.DeleteAccount(7));
    }

    [Fact]
    public void AnErrorOfThePrimaryIsNotHiddenByTheLegacyStore()
    {
        legacy.Write(7, "a.jpg", B);
        primary.Fail("Read", new R2Exception("R2 GetObject: HTTP 503"));
        Assert.Throws<R2Exception>(() => store.Read(7, "a.jpg"));  // a bucket that cannot answer is not a picture that is missing
    }

    [Fact]
    public void ListIsTheUnionByNameAndThePrimaryEntryWins()
    {
        primary.Write(7, "b.jpg", A);
        primary.Write(7, "a.jpg", A);
        legacy.Write(7, "a.jpg", B);
        legacy.Write(7, "c.jpg", B);
        legacy.Write(8, "other.jpg", B);
        var all = store.List(7);
        Assert.Equal(["a.jpg", "b.jpg", "c.jpg"], all.Select(p => p.Name));
        Assert.Equal([3L, 3L, 4L], all.Select(p => p.Length));
        Assert.Equal(["c.jpg"], store.List(7, "c").Select(p => p.Name));
    }

    [Fact]
    public void ADeleteGoesToBothAndIsTrueWhenEitherHadTheName()
    {
        primary.Write(7, "both.jpg", A);
        legacy.Write(7, "both.jpg", B);
        legacy.Write(7, "old.jpg", B);
        primary.Write(7, "new.jpg", A);
        Assert.True(store.Delete(7, "both.jpg"));
        Assert.True(store.Delete(7, "old.jpg"));
        Assert.True(store.Delete(7, "new.jpg"));
        Assert.False(store.Delete(7, "none.jpg"));
        Assert.Empty(primary.List(7));
        Assert.Empty(legacy.List(7));  // a picture gone from the bucket does not come back from the folder
    }

    [Fact]
    public void AWriteGoesToThePrimaryOnly()
    {
        legacy.Write(7, "a.jpg", B);
        Assert.True(store.Write(7, "a.jpg", A));
        Assert.Equal(A, primary.Read(7, "a.jpg"));
        Assert.Equal(B, legacy.Read(7, "a.jpg"));  // the old copy is the move's to remove
        Assert.Equal(A, store.Read(7, "a.jpg"));
        Assert.True(store.Write(7, "new.jpg", A));
        Assert.Null(legacy.Read(7, "new.jpg"));
    }

    [Fact]
    public void AWriteOnceNameThatOnlyTheFolderHasStillExists()
    {
        legacy.Write(7, "a.jpg", B);
        Assert.False(store.Write(7, "a.jpg", A, overwrite: false));
        Assert.Null(primary.Read(7, "a.jpg"));
        Assert.True(store.Write(7, "b.jpg", A, overwrite: false));
        Assert.False(store.Write(7, "b.jpg", B, overwrite: false));
    }

    [Fact]
    public void AccountsAreTheUnionAndDeleteAccountGoesToBoth()
    {
        primary.Write(1, "a.jpg", A);
        primary.Write(2, "a.jpg", A);
        legacy.Write(2, "a.jpg", B);
        legacy.Write(3, "a.jpg", B);
        Assert.Equal([1L, 2L, 3L], store.Accounts().Order());
        Assert.Equal(2, store.DeleteAccount(2));  // one in each: a copy not yet removed from the folder counts twice
        Assert.Equal([1L, 3L], store.Accounts().Order());
    }
}
