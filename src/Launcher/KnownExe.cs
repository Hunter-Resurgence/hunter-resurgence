using System.Security.Cryptography;

namespace Resurgence.Launcher;

/// <summary>The exe the launcher knows: the one the fixes hr_core applies are made for (docs/hr-core.md).</summary>
public static class KnownExe
{
    /// <summary>The SHA-256 (lowercase hex) of the exe Steam serves since November 2026 (written as bytes).</summary>
    public static readonly string Sha256 = Convert.ToHexStringLower([38, 250, 59, 103, 124, 212, 15, 46, 213, 173, 25, 87, 221, 136, 153, 61, 48, 190, 35, 47, 217, 235, 142, 213, 114, 82, 247, 150, 121, 111, 45, 58]);

    /// <summary>The exe's SHA-256 (lowercase hex); null when it cannot be read.</summary>
    public static string? Sha256Of(string exe)
    {
        try
        {
            using var f = File.OpenRead(exe);
            return Convert.ToHexStringLower(SHA256.HashData(f));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
