namespace Resurgence.Server;

/// <summary>`server.lock` in the data folder: `serve` holds it shared from before it touches the folder until it ends, a command that writes pictures or deletes accounts on its own holds it alone (docs/server.md#picture-commands-and-the-running-server, #1863).
/// The kernel releases it when the holder ends, however it ends, so a held file means a process that lives: a server that serves, starts or hangs.</summary>
public static class ServerLock
{
    public const string Name = "server.lock";

    /// <summary>The server's hold. Several servers may hold it at once; while a command works on its own, this waits for it to end.</summary>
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
        FileStream held;
        try { held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) when (Held(e)) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Unusable(path, e); }
        // a file system that does not lock (some network shares, DOTNET_SYSTEM_IO_DISABLEFILELOCKING) would call every server gone
        try { using var second = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) when (Held(e)) { return held; }
        held.Dispose();
        throw new InvalidOperationException($"{path}: the file system does not lock files, so this command cannot know that no server is running");
    }

    static InvalidOperationException Unusable(string path, Exception e) => new($"{path} cannot be opened and locked ({e.Message}): the data folder must be on a local file system this user can write", e);

    // another holder: Windows' sharing violation (error 32 as an HResult), or EWOULDBLOCK of flock (11 on Linux, 35 on macOS)
    static bool Held(IOException e) => e.HResult is -2147024864 or 11 or 35;
}
