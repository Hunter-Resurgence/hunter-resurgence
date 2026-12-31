using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>Windows' signature check of a file the launcher loads into the game.</summary>
static class Authenticode
{
    /// <summary>Why a file is not accepted. <paramref name="Final"/>: the answer is about this file, the same at every later start; false: something on this PC kept it from being checked (a chain Windows cannot build yet, a file that cannot be read).</summary>
    public readonly record struct Refused(string Why, bool Final);

    /// <summary>Why <paramref name="file"/> is not accepted: it is not signed, its signer is not <paramref name="own"/>'s, or Windows does not accept its signature. Null when it is accepted, also when <paramref name="own"/> (the launcher)
    /// is not signed itself: a self-built one has nothing to compare with, which the log says. <paramref name="verify"/> stands for <see cref="Verify"/> in tests.</summary>
    public static Refused? Refusal(string file, string? own, ILogger? log, Func<string, int>? verify = null)
    {
        byte[]? ours, theirs;
        try { ours = Signer(own ?? throw new FileNotFoundException("Windows does not tell which file it is")); }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException) { return new("the launcher's own signature cannot be read: " + e.Message, false); }
        if (ours is null)
        {
            log?.LogInformation("The signature of the closed fixes part is not checked: this launcher is not signed");
            return null;
        }
        try { theirs = Signer(file); }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException) { return new("its signature cannot be read: " + e.Message, false); }
        if (theirs is null) return new("it is not signed", true);
        if (!theirs.AsSpan().SequenceEqual(ours)) return new("it is signed by someone else", true);
        var status = (verify ?? Verify)(file);
        // every other answer than BadDigest (an unknown root, a chain that cannot be built) may differ once Windows has what it lacked
        return status == 0 ? null : new($"Windows does not accept it, 0x{status:X8}", status == BadDigest);
    }

    /// <summary>TRUST_E_BAD_DIGEST: the content is not what was signed.</summary>
    const int BadDigest = -2146869232;

    /// <summary>CRYPT_E_NO_MATCH: the file was read and has no signature.</summary>
    const int NoSignature = -2146885623;

    /// <summary>The certificate a file is signed with; null when it is not signed. Throws when the file cannot be read.</summary>
    static byte[]? Signer(string path)
    {
        try
        {
            // obsolete in favour of X509CertificateLoader, which loads certificate files and does not read the signature of a signed one
#pragma warning disable SYSLIB0057
            using var certificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return certificate.GetRawCertData();
        }
        catch (CryptographicException e) when (e.HResult == NoSignature) { return null; }
    }

    /// <summary><c>WinVerifyTrust</c> of the file's embedded signature, with no window, no revocation check and no download: 0 when it holds.</summary>
    public static int Verify(string file)
    {
        var path = Marshal.StringToHGlobalUni(file);
        var info = Marshal.AllocHGlobal(Marshal.SizeOf<FileInfo>());
        try
        {
            Marshal.StructureToPtr(new FileInfo { Size = (uint)Marshal.SizeOf<FileInfo>(), Path = path }, info, false);
            // no window, no revocation check, a file, no state to keep; chains from what the PC already has
            var data = new Data { Size = (uint)Marshal.SizeOf<Data>(), Ui = 2, Revocation = 0, Choice = 1, File = info, Flags = 0x1000 };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            return WinVerifyTrust(-1, ref action, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(info);
            Marshal.FreeHGlobal(path);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfo
    {
        public uint Size;
        public nint Path, Handle, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Data
    {
        public uint Size;
        public nint PolicyCallbackData, SipClientData;
        public uint Ui, Revocation, Choice;
        public nint File;
        public uint StateAction;
        public nint StateData, UrlReference;
        public uint Flags, UiContext;
        public nint SignatureSettings;
    }

    [DllImport("wintrust.dll")]
    static extern int WinVerifyTrust(nint window, ref Guid action, ref Data data);
}
