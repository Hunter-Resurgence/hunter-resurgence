using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The read of the database before a pass over whole tables (#2386).</summary>
public sealed class ReadAheadTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory().FullName;

    string Db => Path.Combine(dir, "state.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void OnlyAStartThatFillsATableReadsAhead()
    {
        Assert.DoesNotContain("read ahead", ConsoleText(() => new Store(Db), mayBeEmpty: true));  // a new database
        Assert.DoesNotContain("read ahead", ConsoleText(() => new Store(Db), mayBeEmpty: true));  // nothing due
        using (var con = new Store(Db).Open())
            con.Exec("UPDATE aggregate_marks SET fingerprint = 'other rules' WHERE name = 'bests'");

        var start = ConsoleText(() => new Store(Db), mayBeEmpty: true);

        Assert.Contains("read ahead: ", start);
        Assert.Contains("MiB of the database in", start);
    }

    [Fact]
    public void NothingIsReadThatCannotStayInMemory()
    {
        File.WriteAllBytes(Db, new byte[3 << 20]);

        var line = ConsoleText(() => ReadAhead.Database(Db, free: 2 << 20));

        Assert.Contains("not done", line);
    }

    [Fact]
    public void AReadThatFailsIsLoggedAndTheCallerGoesOn()
    {
        File.WriteAllBytes(Db, new byte[3 << 20]);
        using var held = new FileStream(Db, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var line = ConsoleText(() => ReadAhead.Database(Db, free: long.MaxValue));

        Assert.Contains("read ahead: failed, the start goes on without it", line);
    }

    [Fact]
    public void TheReadStopsAtItsTimeLimit()
    {
        File.WriteAllBytes(Db, new byte[3 << 20]);

        var line = ConsoleText(() => ReadAhead.Database(Db, limit: TimeSpan.Zero, free: long.MaxValue));

        Assert.Contains("read ahead: 0 of 3 MiB", line);
    }
}
