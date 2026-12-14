using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>#1812: which game is the launcher's own (the one it may close, end, watch and bring forward) and the lock that lets one start at a time.</summary>
public sealed class GameOwnerTests
{
    [Fact]
    public void OnlyTheLatestStartedGameThatStillRunsIsOwn()
    {
        var owner = new GameOwner();
        Assert.False(owner.Running);
        Assert.False(owner.Owns(41));
        Assert.Empty(owner.Ids);

        var exited = false;
        owner.Set(new GameProcess(() => false, () => exited ? 0 : null) { Id = 41 });
        Assert.True(owner.Running);
        Assert.True(owner.Owns(41));
        Assert.False(owner.Owns(42)); // another process of the same exe is not
        Assert.Equal([41], owner.Ids);

        exited = true; // an id that Windows later gives to another program is not the game any more
        Assert.False(owner.Running);
        Assert.False(owner.Owns(41));
        Assert.Empty(owner.Ids);
        Assert.Null(owner.Game);

        owner.Set(new GameProcess(() => false, () => null) { Id = 43 });
        Assert.True(owner.Owns(43));
        Assert.False(owner.Owns(41));
        Assert.True(owner.Started);
        Assert.False(new GameOwner().Started);
    }

    [Fact]
    public void ADisposedGameIsNoLongerOwn()
    {
        var owner = new GameOwner();
        var game = new GameProcess(() => false, () => null) { Id = 41 };
        owner.Set(game);
        game.Dispose();
        Assert.False(owner.Running);
    }

    [Fact]
    public void TheStartLockRefusesASecondHolderOnAnotherThreadUntilItIsReleased()
    {
        var name = "hunter-resurgence-test-" + Guid.NewGuid().ToString("N");
        bool? Try()
        {
            bool? got = null;
            var t = new Thread(() => { using var l = GameStartLock.TryTake(name); got = l is not null; });
            t.Start();
            t.Join();
            return got;
        }

        var first = GameStartLock.TryTake(name);
        Assert.NotNull(first);
        Assert.False(Try()); // another launcher's start
        first.Dispose();
        Assert.True(Try());
        Assert.True(Try()); // and each of those released it again
    }
}
