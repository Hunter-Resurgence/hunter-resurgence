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
        var created = DateTime.UtcNow.AddHours(-1);
        owner.Set(new GameProcess(() => false, () => exited ? 0 : null) { Id = 41, Times = () => (created, exited ? created.AddMinutes(5) : null) });
        Assert.True(owner.Running);
        Assert.True(owner.Owns(41));
        Assert.False(owner.Owns(42)); // another process of the same exe is not
        Assert.Equal([41], owner.Ids);

        exited = true; // an id that Windows later gives to another program is not the game any more
        Assert.False(owner.Running);
        Assert.False(owner.Owns(41));
        Assert.Empty(owner.Ids);
        Assert.Null(owner.Game);

        owner.Set(new GameProcess(() => false, () => null) { Id = 43, Times = () => (created.AddMinutes(10), null) });
        Assert.True(owner.Owns(43));
        Assert.False(owner.Owns(41));
        Assert.Equal([41, 43], owner.Past.Select(p => p.Pid)); // the games it started, the first one with the end it was seen to have
        Assert.NotNull(owner.Past[0].End);
        Assert.Null(owner.Past[1].End);
        Assert.Empty(new GameOwner().Past);
    }

    // the end of a game is the exit time of its process, read from its handle; once the handle is closed the id may be anybody's and the game names no process
    [Fact]
    public void ThePastGamesCarryTheProcessesOwnCreationAndExitTimesWhileTheHandleIsHeld()
    {
        var created = DateTime.UtcNow.AddHours(-2);
        var exited = created.AddMinutes(7);
        var owner = new GameOwner();
        var game = new GameProcess(() => false, () => 0) { Id = 41, Times = () => (created, exited) };
        owner.Set(game);

        var only = Assert.Single(owner.Past);
        Assert.Equal((41, created, exited), (only.Pid, only.Start, only.End));

        var running = new GameProcess(() => false, () => null) { Id = 42, Times = () => (created.AddMinutes(1), null) };
        owner.Set(running);
        Assert.Null(owner.Past[1].End);

        game.Dispose(); // the Steam retry's first process, or a game the watch is done with
        Assert.Equal([42], owner.Past.Select(p => p.Pid));
    }

    // #1829: no wall clock stands in for what the process does not tell: no creation time or a gone process without an exit time names no game
    [Fact]
    public void AGameWithoutItsOwnCreationOrExitTimeIsNotAPastGame()
    {
        var owner = new GameOwner();
        owner.Set(new GameProcess(() => false, () => null) { Id = 41 }); // runs, creation unknown
        owner.Set(new GameProcess(() => false, () => 0) { Id = 42, Times = () => (DateTime.UtcNow.AddHours(-1), null) }); // gone, exit unknown
        Assert.Empty(owner.Past);
    }

    static ClientCopy Helper(int id, int parent, DateTime started, bool byIdOnly = false) => new(id, parent, "client.exe --type=gpu-process", started, 1, false, ClientCopies.StillActive, false) { ByIdOnly = byIdOnly };

    // #1829: the helpers seen while the handle is open stay own after it is closed, by id and exact creation time; nothing else that fits the old run does
    [Fact]
    public void AHelperVerifiedWhileTheHandleIsOpenStaysOwnAfterItIsClosedAndNothingElseDoes()
    {
        var created = new DateTime(DateTime.UtcNow.AddHours(-2).Ticks / 10 * 10, DateTimeKind.Utc); // on a microsecond, as a row reads
        var owner = new GameOwner();
        var game = new GameProcess(() => false, () => 0) { Id = 41, Times = () => (created, created.AddMinutes(10)) };
        owner.Set(game);
        var helper = Helper(77, 41, created.AddMinutes(3));
        var child = Helper(78, 77, created.AddMinutes(4)); // a helper's child: never own, whatever its time
        var older = Helper(79, 41, created.AddMinutes(-3)); // a process that held the id before the game
        var byId = Helper(80, 41, created.AddMinutes(2), byIdOnly: true); // its row was taken by id alone
        owner.Verify(game, [helper, child, older, byId]);
        game.Dispose();

        Assert.Empty(owner.Past);
        Assert.Equal([77], owner.OwnLeftovers([helper, child, older, byId]).Select(c => c.Id));
        // the same id with another creation time (a recycled id), even a tick off, is not it
        Assert.Empty(owner.OwnLeftovers([Helper(77, 41, helper.Started!.Value.AddTicks(10)), Helper(77, 41, helper.Started!.Value.AddTicks(-1))]));
        // and a game that was never verified before its handle closed leaves nothing
        var other = new GameOwner();
        var later = new GameProcess(() => false, () => 0) { Id = 41, Times = () => (created, created.AddMinutes(10)) };
        other.Set(later);
        later.Dispose();
        Assert.Empty(other.OwnLeftovers([helper]));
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
