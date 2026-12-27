using System.Runtime.InteropServices;
using System.Text;

namespace Resurgence.Launcher;

/// <summary>The size of a drive's logical sectors: the game read its archives in steps that Windows refuses on a drive with 4096-byte sectors (#2616), so the problem report names it.</summary>
static class DriveSectors
{
    /// <summary>In bytes, for the drive that holds <paramref name="path"/> (which need not exist; a drive mounted in a folder counts as that drive); null when Windows does not say.</summary>
    public static int? Size(string path)
    {
        var root = new StringBuilder(path.Length + 2);
        return GetVolumePathNameW(Path.GetFullPath(path), root, root.Capacity) && GetDiskFreeSpaceW(root.ToString(), out _, out var bytes, out _, out _) ? (int)bytes : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool GetVolumePathNameW(string path, StringBuilder root, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint clusters);
}
