namespace Resurgence.Server;

/// <summary>The two held files of the data folder. `one-server.lock`: `serve` holds it alone, so a folder has one server (#2621).
/// `server.lock`: `serve` holds it shared from before it touches the folder until it ends, a command that writes pictures or deletes accounts on its own holds it alone (docs/server.md#picture-commands-and-the-running-server, #1863).
/// The kernel releases a hold when the holder ends, however it ends, so a held file means a process that lives: a server that serves, starts or hangs.</summary>
public static class ServerLock
{
    public const string Name = "server.lock";
    public const string OneServerName = "one-server.lock";

    /// <summary>The server's first hold. Null when another server has the folder; of two that start at the same moment, one gets it.</summary>
    public static FileStream? TryOneServer(string dataDir) => TryHold(Path.Combine(dataDir, OneServerName), FileAccess.Read);

    /// <summary>The server's hold on `server.lock`, shared, taken after <see cref="TryOneServer"/>; while a command works on its own, this waits for it to end.</summary>
    public static async Task<FileStream> ServeAsync(string dataDir, Action<string> log, CancellationToken stop)
    {
        var path = Path.Combine(dataDir, Name);
        for (var waited = false; ; waited = true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read); }
            catch (IOException e) when (Held(e))
            {
                if (!waited) log($"waiting for an admin command to finish ({path})");
                await Task.Delay(500, stop);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Unusable(path, e); }
        }
    }

    /// <summary>Null when a server, or another such command, holds the file. Throws <see cref="InvalidOperationException"/> where that cannot be known.</summary>
    public static FileStream? TryAlone(string dataDir)
    {
        var path = Path.Combine(dataDir, Name);
        if (TryHold(path, FileAccess.ReadWrite) is not { } held) return null;
        // a file system that does not lock (some network shares, DOTNET_SYSTEM_IO_DISABLEFILELOCKING) would call every server gone
        try { using var second = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) when (Held(e)) { return held; }
        held.Dispose();
        throw new InvalidOperationException($"{path}: the file system does not lock files, so this command cannot know that no server is running");
    }

    // the file held alone; null when another handle, of another process or of this one, holds it
    static FileStream? TryHold(string path, FileAccess access)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, access, FileShare.None); }
        catch (IOException e) when (Held(e)) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Unusable(path, e); }
    }

    static InvalidOperationException Unusable(string path, Exception e) => new($"{path} cannot be opened and locked ({e.Message}): the data folder must be on a local file system this user can write", e);

    // another holder: Windows' sharing violation (error 32 as an HResult), or EWOULDBLOCK of flock (11 on Linux, 35 on macOS)
    static bool Held(IOException e) => e.HResult is -2147024864 or 11 or 35;
}
