using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Resurgence.Launcher;

/// <summary>The size of a drive's logical sectors: Windows refuses the game's own way to read its archives on a drive with 4096-byte sectors (#2616), so the problem report names it.</summary>
static class DriveSectors
{
    /// <summary>In bytes, of the drive <paramref name="path"/> really lies on, links and drives mounted in a folder followed; for a path that does not exist, of its nearest folder that does. Null when Windows does not say.</summary>
    public static int? Size(string path)
    {
        for (var at = Path.GetFullPath(path); at is not null; at = Path.GetDirectoryName(at))
        {
            if (!Path.Exists(at)) continue;
            using var file = CreateFileW(at, 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics, 0);
            return !file.IsInvalid && GetFileInformationByHandleEx(file, FileStorageInfo, out var info, Marshal.SizeOf<StorageInfo>()) && info.LogicalBytesPerSector > 0 ? (int)info.LogicalBytesPerSector : null;
        }
        return null;
    }

    /// <summary>The sector sizes of the drives <paramref name="paths"/> lie on, each once, as the report says them (<paramref name="size"/>: <see cref="Size"/> unless a test replaces it).</summary>
    public static string Text(IEnumerable<string> paths, Func<string, int?>? size) =>
        string.Join(", ", paths.Select(p => (size ?? Size)(p) is { } bytes ? $"{bytes} bytes" : "unknown").Distinct());

    const int FileStorageInfo = 16;
    const uint BackupSemantics = 1 << 25; // FILE_FLAG_BACKUP_SEMANTICS: a folder can be opened too

    [StructLayout(LayoutKind.Sequential)]
    struct StorageInfo { public uint LogicalBytesPerSector, PhysicalForAtomicity, PhysicalForPerformance, EffectiveForAtomicity, Flags, SectorAlignment, PartitionAlignment; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);
    [DllImport("kernel32.dll")] static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out StorageInfo info, int size);
}
