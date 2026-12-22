using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>#1466: the file Windows refuses the game at its start is the first copy the loader would open, followed through the imports in its search order, even when it may still be read.</summary>
public sealed class StartFilesTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory().FullName;
    string Game => Path.Combine(dir, "game");
    string SystemDir => Path.Combine(dir, "system");
    static readonly HashSet<string> Mapped = new(StringComparer.OrdinalIgnoreCase) { "kernel32.dll" };

    public StartFilesTests()
    {
        // the exe imports a known DLL (mapped by Windows, never looked for), one of its own that imports a system DLL, and one found nowhere
        Pe(Path.Combine(Game, "game.exe"), "kernel32.dll", "own.dll", "missing.dll");
        Pe(Path.Combine(Game, "own.dll"), "sys.dll");
        Pe(Path.Combine(SystemDir, "sys.dll"));
    }

    public void Dispose() => Directory.Delete(dir, true);

    string? Refused() => StartFiles.Refused(Path.Combine(Game, "game.exe"), [SystemDir], Mapped);

    [Fact]
    public void ACopyInTheGameFolderThatMayBeReadButNotRunIsNamedBeforeTheGoodOneInTheSystemFolder()
    {
        Assert.Null(Refused());

        var shadow = Path.Combine(Game, "sys.dll");
        Pe(shadow);
        Assert.Null(Refused());
        Deny(shadow);
        File.ReadAllBytes(shadow); // still readable
        Assert.Equal(shadow, Refused());
    }

    [Fact]
    public void ARefusedCopyOfAKnownDllIsNotNamedWindowsNeverOpensIt()
    {
        var known = Path.Combine(Game, "kernel32.dll");
        Pe(known);
        Deny(known);
        Assert.Null(Refused());
    }

    [Fact]
    public void AnImportNameAddressOf2GbOrMoreEndsTheTableInsteadOfThrowing()
    {
        var exe = Path.Combine(Game, "game.exe");
        var b = File.ReadAllBytes(exe);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(512 + 12), int.MinValue); // the first descriptor's name
        File.WriteAllBytes(exe, b);
        Assert.Null(Refused());
    }

    [Fact]
    public void APathFolderInSystem32IsTheOneTheGameSeesIn32BitSystem()
    {
        var x86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        var path = $@"{Environment.SystemDirectory.ToUpperInvariant()}\;{Environment.SystemDirectory}\Wbem;{dir}";
        Assert.Equal(new[] { x86, $@"{x86}\Wbem", dir }, StartFiles.Searched(path).TakeLast(3));
    }

    internal static void Deny(string path)
    {
        var file = new FileInfo(path);
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ExecuteFile, AccessControlType.Deny));
        file.SetAccessControl(acl);
    }

    /// <summary>A small PE32 file whose import table names <paramref name="imports"/>: one section at 0x1000 holding the descriptors, then the names.</summary>
    internal static void Pe(string path, params string[] imports)
    {
        var b = new byte[0x400];
        void U16(int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), (ushort)v);
        void U32(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), v);
        U16(0, 0x5A4D); // MZ
        U32(0x3C, 0x40);
        U32(0x40, 0x4550); // PE\0\0
        U16(0x44, 0x14C); // i386
        U16(0x46, 1); // one section
        U16(0x54, 224); // optional header size
        const int opt = 0x58, section = opt + 224, raw = 0x200, rva = 0x1000;
        U16(opt, 0x10B); // PE32
        U32(opt + 32, 0x1000); // section alignment
        U32(opt + 36, 0x200); // file alignment
        U32(opt + 92, 16); // data directories
        U32(opt + 104, rva); // import table
        U32(opt + 108, 20 * (imports.Length + 1));
        U32(section + 8, 0x200); // virtual size
        U32(section + 12, rva);
        U32(section + 16, 0x200); // raw size
        U32(section + 20, raw);
        var name = 20 * (imports.Length + 1);
        for (var i = 0; i < imports.Length; i++)
        {
            U32(raw + 20 * i + 12, rva + name);
            name += Encoding.ASCII.GetBytes(imports[i], b.AsSpan(raw + name)) + 1;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, b);
    }
}
