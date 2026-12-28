// The database read once from front to back before a pass over whole tables (#2386): the pass reads pages all over the file under the write lock, several times slower from disk than from the host's memory, and a sequential
// read brings them there in seconds.
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Resurgence.Server;

static class ReadAhead
{
    // on Linux, closing any handle of a file drops every lock the process holds on it, SQLite's on state.db included: the handles stay open for the life of the process (one per pass that reads ahead)
    static readonly List<SafeFileHandle> Held = [];

    /// <summary>The memory the process can still take, the host's file cache included (in a container with a memory limit, what is left of it).</summary>
    static long Free()
    {
        GC.Collect(0);  // the figures are those of the last collection: none yet at a start
        var memory = GC.GetGCMemoryInfo();
        return memory.TotalAvailableMemoryBytes - memory.MemoryLoadBytes;
    }

    /// <summary>Reads the database at <paramref name="path"/> and its WAL into the host's file cache and logs one line. Not when they are larger than the free memory (they could not all stay, and would only push other files out);
    /// after <paramref name="limit"/> it stops where it is, so that a slow disk costs no more than that. A read that fails is logged and the caller goes on. <paramref name="free"/>: a test's free memory.</summary>
    public static void Database(string path, TimeSpan? limit = null, long? free = null)
    {
        string[] files = [.. new[] { path, path + "-wal" }.Where(File.Exists)];
        var size = files.Sum(f => new FileInfo(f).Length);
        var room = free ?? Free();
        if (size > room)
        {
            Console.WriteLine($"read ahead: not done, the database ({size >> 20} MiB) is larger than the free memory ({room >> 20} MiB)");
            return;
        }
        var time = Stopwatch.StartNew();
        var until = limit ?? TimeSpan.FromSeconds(30);
        var buffer = GC.AllocateUninitializedArray<byte>(4 << 20);
        var read = 0L;
        try
        {
            foreach (var file in files)
            {
                var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
                if (!OperatingSystem.IsWindows()) Held.Add(handle);  // before a read can throw: a handle dropped here would be closed by the collector
                long at = 0;
                for (int n; time.Elapsed < until && (n = RandomAccess.Read(handle, buffer, at)) > 0; at += n) { }
                read += at;
                if (OperatingSystem.IsWindows()) handle.Dispose();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)  // only the time it saves is lost
        {
            Console.WriteLine($"read ahead: failed, the start goes on without it: {e.Message}");
            return;
        }
        Console.WriteLine($"read ahead: {read >> 20} of {size >> 20} MiB of the database in {time.Elapsed.TotalSeconds:0.0} s");
    }
}
