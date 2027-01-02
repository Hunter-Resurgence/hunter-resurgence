using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The launcher's side of hr_core (docs/hr-core.md): the page it writes into the suspended game, the answer it waits for, and the log it makes of the report.</summary>
public class HrCoreTests
{
    const uint Image = 4194304, Entry = 4096, Imports = 8192;
    /// <summary>The synthetic exe's import slots: GetModuleHandleA and GetProcAddress (with an import by ordinal and Sleep before them) from an API set, GetModuleHandleW from kernel32.</summary>
    const uint GetModuleA = 8712, GetProc = 8716, GetModuleW = 9216;
    /// <summary>Where the test DLL's <c>init</c> is.</summary>
    const uint InitAt = 4660;
    const string Canonical = "game.example.test", Host = "play.example.test";
    static readonly byte[] EntryBytes = [85, 139, 236, 131, 236, 16, 83, 86];

    /// <summary>A suspended game whose memory is the exe's image and the pages the launcher allocates (each its own, at 1 << 28 and every 1 MB after); <see cref="Init"/> plays hr_core when the game is resumed.</summary>
    sealed class Game(uint image, byte[] memory) : ISuspendedGame
    {
        public byte[] Memory => memory;
        public readonly List<(uint At, byte[] Bytes, bool Executable)> Pages = [];
        public List<(uint Address, byte[] Bytes)> Writes { get; } = [];
        public bool Resumed, Killed, ResumeFails;
        /// <summary>The game is gone: every read fails.</summary>
        public bool Gone;
        public int? ExitCode { get; set; }
        /// <summary>What hr_core does once the game runs, given the block's address.</summary>
        public Action<Game, uint>? Init;
        /// <summary>What hr_core does when the launcher writes <c>go</c>.</summary>
        public Action<Game, uint>? OnGo;
        public uint Image => image;
        /// <summary>The page of the launch block: the last one allocated (a payload's and the routine's come first).</summary>
        public uint Block => Pages[^1].At;

        public byte[]? Read(uint address, int count)
        {
            if (Gone) return null;
            if (Find(address, count) is { } m) return m.Bytes[(int)(address - m.At)..][..count];
            return image != 0 && address >= image && address - image + count <= memory.Length ? memory[(int)(address - image)..][..count] : null;
        }

        (uint At, byte[] Bytes)? Find(uint address, int count)
        {
            foreach (var (at, bytes, _) in Pages)
                if (address >= at && address - at + count <= bytes.Length) return (at, bytes);
            return null;
        }

        public bool Write(uint address, byte[] bytes)
        {
            Writes.Add((address, bytes));
            Poke(address, bytes);
            if (Resumed && address == Block + HrCore.GoAt) OnGo?.Invoke(this, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
            return true;
        }

        /// <summary>Writes as the game itself does: not one of the launcher's writes.</summary>
        public void Poke(uint address, byte[] bytes)
        {
            if (Find(address, bytes.Length) is { } m) bytes.CopyTo(m.Bytes, address - m.At);
            else bytes.CopyTo(memory, address - image);
        }

        public uint Allocate(int size, bool executable = true)
        {
            var at = 268435456 + 1048576 * (uint)Pages.Count;
            Pages.Add((at, new byte[size], executable));
            return at;
        }

        public bool Resume()
        {
            if (ResumeFails) return false;
            Resumed = true;
            Init?.Invoke(this, Block);
            return true;
        }

        public void Kill() => Killed = true;

        public uint U32(uint address) => BinaryPrimitives.ReadUInt32LittleEndian(Read(address, 4));
    }

    static void Put(byte[] b, uint at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan((int)at), value);

    /// <summary>A hint and a name at <paramref name="at"/>; returns <paramref name="at"/>.</summary>
    static uint Name(byte[] m, uint at, string name)
    {
        Encoding.ASCII.GetBytes(name + "\0").CopyTo(m, at + 2);
        return at;
    }

    /// <summary>
    /// A 32-bit exe's image: its headers, its entry's bytes and two DLLs' imports, the first with a lookup table (an import by ordinal, <c>Sleep</c>, <c>GetModuleHandleA</c>, <c>GetProcAddress</c>), the second (only with
    /// <paramref name="wide"/>) without one, its slot holding the name of <c>GetModuleHandleW</c> as the loader leaves it until the game runs. <paramref name="proc"/>: the name the first DLL's last import has.
    /// </summary>
    static Game Exe(bool wide = true, string proc = "GetProcAddress")
    {
        var m = new byte[16384];
        "MZ"u8.CopyTo(m);
        Put(m, 60, 128);
        "PE\0\0"u8.CopyTo(m.AsSpan(128));
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(152), 267);
        Put(m, 168, Entry);
        Put(m, 244, 16);
        Put(m, 256, Imports);
        EntryBytes.CopyTo(m, Entry);
        uint[] thunks = [2147483664, Name(m, 9472, "Sleep"), Name(m, 9504, "GetModuleHandleA"), Name(m, 9536, proc)];
        for (var i = 0; i < thunks.Length; i++)
        {
            Put(m, 8448 + 4 * (uint)i, thunks[i]);
            Put(m, 8704 + 4 * (uint)i, thunks[i]);
        }
        Encoding.ASCII.GetBytes("api-ms-win-core-libraryloader-l1-2-0.dll\0").CopyTo(m, 8960);
        Put(m, Imports, 8448);
        Put(m, Imports + 12, 8960);
        Put(m, Imports + 16, 8704);
        if (wide)
        {
            Encoding.ASCII.GetBytes("KERNEL32.dll\0").CopyTo(m, 9024);
            Put(m, Imports + 32, 9024);
            Put(m, Imports + 36, GetModuleW);
            Put(m, GetModuleW, Name(m, 9568, "GetModuleHandleW"));
        }
        return new(Image, m);
    }

    /// <summary>A minimal 32-bit DLL whose one export is named <paramref name="export"/>, at <see cref="InitAt"/>.</summary>
    internal static string Dll(TempDir dir, string export = "init")
    {
        var f = new byte[1024];
        "MZ"u8.CopyTo(f);
        Put(f, 60, 64);
        "PE\0\0"u8.CopyTo(f.AsSpan(64));
        // the file header: i386, one section, the optional header's size, a DLL
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(68), 332);
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(70), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(84), 224);
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(86), 8450);
        // the optional header (PE32): the alignments, the image's and the headers' size, the directories, the export directory
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(88), 267);
        Put(f, 88 + 28, 268435456);
        Put(f, 88 + 32, 4096);
        Put(f, 88 + 36, 512);
        Put(f, 88 + 56, 8192);
        Put(f, 88 + 60, 512);
        Put(f, 88 + 92, 16);
        Put(f, 88 + 96, 4096);
        Put(f, 88 + 100, 80);
        // the one section: 512 bytes at 4096, from the file's offset 512
        ".edata"u8.CopyTo(f.AsSpan(312));
        Put(f, 320, 512);
        Put(f, 324, 4096);
        Put(f, 328, 512);
        Put(f, 332, 512);
        Put(f, 348, 1073741888);
        // the export directory: one function, one name
        Put(f, 512 + 12, 4160);
        Put(f, 512 + 16, 1);
        Put(f, 512 + 20, 1);
        Put(f, 512 + 24, 1);
        Put(f, 512 + 28, 4136);
        Put(f, 512 + 32, 4140);
        Put(f, 512 + 36, 4144);
        Put(f, 512 + 40, InitAt);
        Put(f, 512 + 44, 4176);
        Encoding.ASCII.GetBytes("t.dll\0").CopyTo(f, 512 + 64);
        Encoding.ASCII.GetBytes(export + "\0").CopyTo(f, 512 + 80);
        var path = Path.Combine(dir.Path, "hr_core.dll");
        File.WriteAllBytes(path, f);
        return path;
    }

    /// <summary>hr_core's answer: the report, then the status.</summary>
    static Action<Game, uint> Answer(uint status, string report = "") => (game, block) =>
    {
        var text = Encoding.UTF8.GetBytes(report);
        game.Poke(game.U32(block + 384), text);
        game.Poke(block + HrCore.ReportLenAt, BitConverter.GetBytes((uint)text.Length));
        game.Poke(block + HrCore.StatusAt, BitConverter.GetBytes(status));
    };

    // the spellings hr_core's content_folder::spell is tested on too: the two must give the server the same answer (#2186)
    [Fact]
    public void TheContentFoldersPathIsSpelledAsHrCoreSpellsItOnTheSharedCases()
    {
        var file = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "content_walk.json"))).RootElement;
        foreach (var c in file.GetProperty("spellings").EnumerateArray())
        {
            var (path, page) = (c.GetProperty("path").GetString()!, c.GetProperty("page").GetUInt32());
            // page 0 has no bytes of its own: the same as under the system's code page
            var want = page == 0 ? HrCore.Spell(path, GetACP(), _ => null)
                : c.GetProperty("bytes") is { ValueKind: System.Text.Json.JsonValueKind.Array } b ? b.EnumerateArray().Select(x => x.GetByte()).ToArray() : null;
            Assert.Equal(want, HrCore.Spell(path, page, _ => null));
        }
        Assert.Equal("C:\\a"u8.ToArray(), HrCore.Spell(@"C:\a", 1252, _ => throw new InvalidOperationException()));
        Assert.Equal("C:\\USER~1"u8.ToArray(), HrCore.Spell("C:\\\u00e9", 1252, _ => @"C:\USER~1"));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern uint GetACP();

    [Theory]
    [InlineData(null, 1, "PathUnreadable")]
    [InlineData(199, 1, "Found")] // the folder's own limit of 200 bytes decides: the short archive leaves room below 259
    [InlineData(200, 1, "Refused")]
    [InlineData(154, 100, "Found")] // 259 bytes with the archive below it
    [InlineData(155, 100, "Refused")]
    public void TheContentsAnswerFollowsTheBytesOfTheFoldersSpelling(int? bytes, int name, string want)
    {
        var root = Path.Combine(Path.GetTempPath(), "hr-spell-" + Guid.NewGuid().ToString("N"));
        var content = Directory.CreateDirectory(Path.Combine(root, "hunter-resurgence", "content")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(content, new string('p', name) + ".arc"), "x");
            File.WriteAllText(Path.Combine(content, new string('p', name) + ".tab"), "x");
            Assert.Equal(want, HrCore.ContentIn(root, new LauncherProfile(false), _ => bytes is { } n ? new byte[n] : null).ToString());
        }
        finally { Directory.Delete(root, true); }
    }

    // as hr_core's a_table_that_cannot_be_opened_for_reading_refuses_the_mount: the game could not read such a table either
    [Fact]
    public void ATableThatCannotBeOpenedForReadingRefusesTheContent()
    {
        var root = Path.Combine(Path.GetTempPath(), "hr-tab-" + Guid.NewGuid().ToString("N"));
        var content = Directory.CreateDirectory(Path.Combine(root, "hunter-resurgence", "content")).FullName;
        try
        {
            var tab = Path.Combine(content, "pack.tab");
            File.WriteAllText(Path.Combine(content, "pack.arc"), "x");
            File.WriteAllText(tab, "x");
            using (File.Open(tab, FileMode.Open, FileAccess.Read, FileShare.None)) // held by another program without sharing
                Assert.Equal(HrCore.Content.Refused, HrCore.ContentIn(root, new LauncherProfile(false)));
            Assert.Equal(HrCore.Content.Found, HrCore.ContentIn(root, new LauncherProfile(false)));
            // access denied: reading the data is denied to everyone
            using var icacls = Process.Start(new ProcessStartInfo("icacls", [tab, "/deny", "*S-1-1-0:(RD)"]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
            icacls.StandardOutput.ReadToEnd();
            icacls.WaitForExit();
            Assert.Equal(0, icacls.ExitCode);
            Assert.Equal(HrCore.Content.Refused, HrCore.ContentIn(root, new LauncherProfile(false)));
        }
        finally { Directory.Delete(root, true); }
    }

    // the cases hr_core's content folder module is tested on too (native/hr_core/tests_data/vectors/content_walk.json, linked into this project): the launcher's check and hr_core's cannot disagree
    [Fact]
    public void TheContentFoldersCheckGivesWhatHrCoresWalkGivesOnTheSharedCases()
    {
        var cases = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "content_walk.json"))).RootElement.GetProperty("cases");
        Assert.True(cases.GetArrayLength() >= 10);
        foreach (var c in cases.EnumerateArray())
        {
            var root = Path.Combine(Path.GetTempPath(), "hr-walk-" + Guid.NewGuid().ToString("N"));
            var content = Path.Combine(root, "hunter-resurgence", "content");
            try
            {
                var elsewhere = Path.Combine(root, "elsewhere");
                Directory.CreateDirectory(elsewhere);
                File.WriteAllText(Path.Combine(elsewhere, "y.arc"), "x");
                File.WriteAllText(Path.Combine(elsewhere, "y.tab"), "x");
                Directory.CreateDirectory(content);
                void Make(string relative, bool withTable)
                {
                    var path = Path.Combine(content, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, "x");
                    if (withTable && path.EndsWith(".arc", StringComparison.Ordinal)) File.WriteAllText(Path.ChangeExtension(path, ".tab"), "x");
                }
                foreach (var f in c.GetProperty("files").EnumerateArray()) Make(f.GetString()!, true);
                foreach (var f in c.GetProperty("alone").EnumerateArray()) Make(f.GetString()!, false);
                foreach (var link in c.GetProperty("links").EnumerateArray())
                {
                    var at = Path.Combine(content, link[0].GetString()!.Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(at)!);
                    using var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{at}\" \"{elsewhere}\"") { CreateNoWindow = true, UseShellExecute = false })!;
                    mk.WaitForExit();
                    Assert.True(Directory.Exists(at), c.GetProperty("name").GetString());
                }
                var want = c.GetProperty("expect").GetString() switch { "found" => HrCore.Content.Found, "none" => HrCore.Content.Nothing, _ => HrCore.Content.Refused };
                Assert.Equal(want, HrCore.ContentIn(root, new LauncherProfile(false)));
                Assert.Equal(want == HrCore.Content.Found, HrCore.HasContent(root, new LauncherProfile(false)));
            }
            finally
            {
                // the junctions first: a recursive delete does not remove a link on Windows
                if (Directory.Exists(content))
                    foreach (var d in Directory.EnumerateDirectories(content, "*", SearchOption.AllDirectories).Where(d => new DirectoryInfo(d).LinkTarget is not null).ToList()) Directory.Delete(d);
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void TheContentFolderIsTheProfilesAndNeedsAnAbsoluteBase()
    {
        var root = Path.Combine(Path.GetTempPath(), "hr-walk-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "hunter-resurgence-staging", "content"));
            File.WriteAllText(Path.Combine(root, "hunter-resurgence-staging", "content", "x.arc"), "");
            File.WriteAllText(Path.Combine(root, "hunter-resurgence-staging", "content", "x.tab"), "");
            Assert.Equal(HrCore.Content.Nothing, HrCore.ContentIn(root, new LauncherProfile(false)));  // the other profile's folder is another one
            Assert.Equal(HrCore.Content.Found, HrCore.ContentIn(root, new LauncherProfile(true)));
            Assert.Equal(HrCore.Content.Nothing, HrCore.ContentIn(null, new LauncherProfile(false)));
            Assert.Equal(HrCore.Content.Nothing, HrCore.ContentIn("", new LauncherProfile(false)));
            Assert.Equal(HrCore.Content.Refused, HrCore.ContentIn("relative", new LauncherProfile(false)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void TheLaunchFlagsAreDistinctPowersOfTwo()
    {
        var flags = typeof(HrCore.Flag).GetFields().Where(f => f.IsLiteral).Select(f => (uint)f.GetRawConstantValue()!).ToList();
        Assert.True(flags.Count >= 7);
        Assert.All(flags, f => Assert.True(uint.IsPow2(f), f.ToString()));
        Assert.Equal(flags.Count, flags.Distinct().Count());
    }

    // an evening start of a seasonal event (the server's day_end: false) asks hr_core for the end of day fix; any other start does not
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEveningStartAsksForTheEndOfDayFix(bool evening)
    {
        using var dir = new TempDir("hr-core-");
        var game = Exe();
        uint flags = 0;
        game.Init = (g, block) => { flags = g.U32(block + 16); Answer(HrCore.Status.Done)(g, block); };
        Assert.True(GameProcess.Patch(game, null, null, launch: new("srv://x", NoDayEnd: evening), dll: Dll(dir)).Resumed);
        Assert.Equal(evening, (flags & HrCore.Flag.NoDayEnd) != 0);
    }

    static int ReportAt(string dll) => (HrCore.PathAt + Encoding.Unicode.GetByteCount(dll + "\0") + 15) & ~15;

    [Fact]
    public void TheBlockHoldsTheStartAtItsOffsetsAndGoFollowsTheAnswer()
    {
        using var dir = new TempDir("hr-core-");
        var dll = Dll(dir);
        var game = Exe();
        byte[] seed = [.. Enumerable.Range(1, 16).Select(i => (byte)i)], payload = [1, 2, 3, 4, 5];
        byte[]? seen = null;
        game.Init = (g, block) => { seen = g.Read(block, HrCore.BlockSize); Answer(HrCore.Status.Done)(g, block); };
        var outcome = HrCore.Start(game, new(HrCore.Flag.Direct | HrCore.Flag.Compression, Canonical, Host, new("srv://x", seed, "launch-1", payload), 1800000000), null, dll);

        Assert.Equal(new HrCore.Outcome(true), outcome);
        Assert.False(game.Killed);
        // the payload in its own data page, the routine's execute-read page, then the block's read-write one
        Assert.Equal([(268435456u, false), (269484032u, true), (270532608u, false)], game.Pages.Select(p => (p.At, p.Executable)));
        Assert.Equal(payload, game.Pages[0].Bytes);
        var block = game.Block;
        var b = seen!;
        uint U(int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
        Assert.Equal("HRLB"u8.ToArray(), b[..4]);
        Assert.Equal((1u, 0u, 0u, 5u, Image + Entry), (U(4), U(8), U(12), U(16), U(20)));
        Assert.Equal(EntryBytes, b[24..32]);
        Assert.Equal(seed, b[32..48]);
        Assert.Equal((268435456u, 5u), (U(48), U(52)));
        Assert.Equal(1800000000ul, BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(56)));
        Assert.Equal([8, .. "launch-1"u8], b[64..73]);
        Assert.Equal([17, .. Encoding.ASCII.GetBytes(Canonical)], b[128..146]);
        Assert.Equal([17, .. Encoding.ASCII.GetBytes(Host)], b[256..274]);
        Assert.Equal((block + (uint)ReportAt(dll), (uint)HrCore.ReportCap, 0u, 0u), (U(384), U(388), U(392), U(396)));
        Assert.Equal(1u, game.U32(block + HrCore.GoAt));
        var go = game.Writes[^1];
        Assert.Equal((block + (uint)HrCore.GoAt, "01000000"), (go.Address, Convert.ToHexString(go.Bytes)));
    }

    [Fact]
    public void AValueThatDoesNotFitItsFieldIsLeftEmpty()
    {
        var b = HrCore.Block(new(0, "gâme.example.test", new string('a', 128), new("srv://x", [1, 2, 3], new string('i', 64))), Image + Entry, EntryBytes, 0, 0, 0);
        Assert.Equal(new byte[16], b[32..48]);
        Assert.Equal([0, 0, 0], new[] { b[64], b[128], b[256] });
        var fits = HrCore.Block(new(0, Canonical, new string('a', 127), new("srv://x", null, new string('i', 63))), Image + Entry, EntryBytes, 0, 0, 0);
        Assert.Equal([63, 17, 127], new[] { fits[64], fits[128], fits[256] });
    }

    [Fact]
    public void TheEntryJumpsToTheRoutineThatLoadsHrCoreThroughTheGamesImports()
    {
        using var dir = new TempDir("hr-core-");
        var dll = Dll(dir);
        foreach (var wide in new[] { true, false })
        {
            var game = Exe(wide);
            game.Init = Answer(HrCore.Status.Done);
            Assert.True(HrCore.Start(game, new(0), null, dll).Resumed);
            var (code, data) = (game.Pages[0].At, game.Block);
            Assert.Equal((268435456u, 269484032u), (code, data));
            var getModule = wide ? GetModuleW : GetModuleA;
            // pushad; pushfd; GetModuleHandle(kernel32); GetProcAddress(it, LoadLibraryW); LoadLibraryW(path); eax += init; init(block); popfd; popad; push entry; ret;
            // the failure: status 4, GetModuleHandle(kernel32) into esi, GetProcAddress(esi, ExitProcess) into edi, GetProcAddress(esi, Sleep), Sleep(120000), ExitProcess(1), pause, jmp to the pause
            var slot = wide ? "00244000" : "08224000";
            var expected = "609C68C0000010FF15" + slot + "85C07432" + "6890000010" + "50FF150C224000" + "85C07422" + "6890011010FFD085C07417"
                + "0534120000" + "6800001010" + "FFD083C4049D61" + "6800104000C3"
                + "C705" + "08001010" + "04000000" + "68C0000010FF15" + slot + "85C0742F" + "89C6"
                + "68A000001056FF150C224000" + "85C0741D" + "89C7" + "68B000001056FF150C224000" + "85C0740B"
                + "68C0D40100" + "FFD0" + "6A01" + "FFD7" + "F390EBFC";
            Assert.Equal(expected, Convert.ToHexString(game.Read(code + HrCore.StubAt, 143)!));
            Assert.Equal(HrCore.Stub(code, data, Image, getModule, GetProc, InitAt, Image + Entry), game.Read(code + HrCore.StubAt, 143));
            Assert.Equal([233, .. BitConverter.GetBytes(code + HrCore.StubAt - (Image + Entry + 5))], game.Read(Image + Entry, 5));
            Assert.Equal("LoadLibraryW\0"u8.ToArray(), game.Read(code + HrCore.LoadLibraryAt, 13));
            Assert.Equal("ExitProcess\0"u8.ToArray(), game.Read(code + HrCore.ExitProcessAt, 12));
            Assert.Equal("Sleep\0"u8.ToArray(), game.Read(code + HrCore.SleepAt, 6));
            Assert.Equal(wide ? Encoding.Unicode.GetBytes("kernel32.dll\0") : "kernel32.dll\0"u8.ToArray(), game.Read(code + HrCore.KernelAt, wide ? 26 : 13));
            Assert.Equal(Encoding.Unicode.GetBytes(dll + "\0"), game.Read(data + HrCore.PathAt, Encoding.Unicode.GetByteCount(dll + "\0")));
        }
    }

    // the failure path sleeps 120 s (the launcher ends the game meanwhile, so no CPU is used), then ends the game itself; only where kernel32, ExitProcess or Sleep is not found does the game spin
    [Fact]
    public void WhenAStepFailsTheRoutineSleeps120SecondsThenCallsExitProcess()
    {
        var stub = HrCore.Stub(268435456, 269484032, Image, GetModuleW, GetProc, InitAt, Image + Entry);
        Assert.Equal(143, stub.Length);
        Assert.True(stub.Length <= HrCore.LoadLibraryAt);
        int Target(int jump) => jump + 2 + (sbyte)stub[jump + 1];
        // the three loading steps fail to the status write (offset 67); the three lookups to the spin, the last 4 bytes
        Assert.Equal([67, 67, 67], new[] { 15, 31, 42 }.Select(j => Target(j)));
        Assert.Equal([stub.Length - 4, stub.Length - 4, stub.Length - 4], new[] { 90, 108, 126 }.Select(j => Target(j)));
        Assert.Equal("F390EBFC", Convert.ToHexString(stub[^4..]));
        Assert.Equal((ushort)0xC705, BinaryPrimitives.ReadUInt16BigEndian(stub.AsSpan(67)));
        Assert.Equal((269484032u + HrCore.StatusAt, HrCore.Status.LoadFailed), (BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(69)), BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(73))));
        // the texts the lookups push: kernel32.dll, ExitProcess, Sleep
        Assert.Equal([268435456u + HrCore.KernelAt, 268435456u + HrCore.ExitProcessAt, 268435456u + HrCore.SleepAt], new[] { 78, 95, 113 }.Select(a => BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(a))));
        // Sleep(120000); ExitProcess(1), through edi
        Assert.Equal(120000u, BinaryPrimitives.ReadUInt32LittleEndian(stub.AsSpan(129)));
        Assert.Equal("FFD06A01FFD7", Convert.ToHexString(stub[133..139]));
    }

    [Fact]
    public void TheRoutineIsInAPageThatCannotBeWrittenAndTheBlockInOneThatCannotRun()
    {
        using var dir = new TempDir("hr-core-");
        var game = Exe();
        var writesAtResume = 0;
        game.Init = (g, block) => { writesAtResume = g.Writes.Count; Answer(HrCore.Status.Done)(g, block); };
        Assert.True(HrCore.Start(game, new(0), null, Dll(dir)).Resumed);
        var (code, data) = (game.Pages[0], game.Pages[1]);
        Assert.Equal((true, false), (code.Executable, data.Executable));
        Assert.Equal(HrCore.CodeSize, code.Bytes.Length);
        Assert.Equal(ReportAt(Path.Combine(dir.Path, "hr_core.dll")) + HrCore.ReportCap, data.Bytes.Length);
        // the routine and its texts are written before the resume, and never after it; the block's page is written to once more, for go
        Assert.Contains(game.Writes.Take(writesAtResume), w => w.Address == code.At);
        Assert.Equal([data.At + (uint)HrCore.GoAt], game.Writes.Skip(writesAtResume).Select(w => w.Address));
        // the block is not in the routine's page and the routine is not in the block's
        Assert.Equal("HRLB"u8.ToArray(), data.Bytes[..4]);
        Assert.NotEqual("HRLB"u8.ToArray(), code.Bytes[..4]);
        Assert.Equal(HrCore.Stub(code.At, data.At, Image, GetModuleW, GetProc, InitAt, Image + Entry), code.Bytes[..143]);
    }

    [Fact]
    public void ExportsAreFoundInTheDllsExportTableAndPayloadKeyedSaysItAcceptsPayloads()
    {
        using var dir = new TempDir("hr-core-");
        Assert.Equal(InitAt, HrCore.ExportRva(Dll(dir), "init"));
        Assert.Null(HrCore.ExportRva(Dll(dir, "other"), "init"));
        Assert.Null(HrCore.ExportRva(Path.Combine(dir.Path, "missing.dll"), "init"));
        File.WriteAllText(Path.Combine(dir.Path, "text.dll"), "not a DLL");
        Assert.Null(HrCore.ExportRva(Path.Combine(dir.Path, "text.dll"), "init"));

        Assert.True(HrCore.AcceptsPayload(Dll(dir, "payload_keyed")));
        Assert.False(HrCore.AcceptsPayload(Dll(dir)));  // the fixes' DLL without a key
        Assert.False(HrCore.AcceptsPayload(Dll(dir, "payload_keyed_not")));
        Assert.False(HrCore.AcceptsPayload(Path.Combine(dir.Path, "missing.dll")));
        Assert.False(HrCore.AcceptsPayload(Path.Combine(dir.Path, "text.dll")));
    }

    // without the DLL, its init or both imports nothing is written and the game is ended
    [Fact]
    public void WhatHrCoreNeedsMissingWritesNothingAndEndsTheGame()
    {
        using var dir = new TempDir("hr-core-");
        var dll = Dll(dir);
        using var other = new TempDir("hr-core-");
        foreach (var (game, path, why) in new[]
        {
            (Exe(), Path.Combine(dir.Path, "missing", "hr_core.dll"), "hr_core.dll is missing or has no init"),
            (Exe(), Dll(other, "other"), "hr_core.dll is missing or has no init"),
            (new Game(0, new byte[16384]), dll, "the game's headers could not be read"),
            (Exe(proc: "GetProcAddresz"), dll, "the game's imports of GetProcAddress and GetModuleHandle could not be found"),
            (Exe(wide: false, proc: "Beep"), dll, "the game's imports of GetProcAddress and GetModuleHandle could not be found"),
        })
        {
            Assert.Equal(new HrCore.Outcome(false, why), HrCore.Start(game, new(0), null, path));
            Assert.Empty(game.Writes);
            Assert.Empty(game.Pages);
            Assert.True(game.Killed);
            Assert.False(game.Resumed);
        }
        // only GetModuleHandleA: it is used, with an ASCII kernel32.dll
        var narrow = Exe(wide: false);
        narrow.Init = Answer(HrCore.Status.Done);
        Assert.True(HrCore.Start(narrow, new(0), null, dll).Resumed);
    }

    // each answer but Done ends the game, and go is never written
    [Theory]
    [InlineData(HrCore.Status.Refused, "host_patch\tn\tthe game's built-in host name is not game_web_host\n", "the game's built-in host name is not game_web_host", false)]
    [InlineData(HrCore.Status.Refused, "", "hr_core refused the start", false)]
    [InlineData(HrCore.Status.LoadFailed, "", "hr_core.dll could not be loaded", false)]
    [InlineData(HrCore.Status.Tampered, "goose_call\ta\t\n", null, true)]
    [InlineData(9u, "", "hr_core answered with status 9", false)]
    public void AnAnswerOtherThanDoneEndsTheGameWithoutGo(uint status, string report, string? refused, bool tampered)
    {
        using var dir = new TempDir("hr-core-");
        var game = Exe();
        game.Init = Answer(status, report);
        var log = new LogLines();
        Assert.Equal(new HrCore.Outcome(false, refused, Tampered: tampered), HrCore.Start(game, new(HrCore.Flag.Direct, Canonical, Host), log, Dll(dir)));
        Assert.True(game.Killed);
        Assert.Equal(0u, game.U32(game.Block + HrCore.GoAt));
        Assert.DoesNotContain(game.Writes, w => w.Address == game.Block + HrCore.GoAt);
        Assert.Empty(log.Seen);
    }

    [Fact]
    public void NoAnswerAGameThatEndsOrAFailedResumeEndTheGame()
    {
        using var dir = new TempDir("hr-core-");
        var dll = Dll(dir);
        var silent = Exe();
        var waited = Stopwatch.StartNew();
        Assert.Equal(new HrCore.Outcome(false, "hr_core did not answer"), HrCore.Start(silent, new(0), null, dll, TimeSpan.FromMilliseconds(50)));
        Assert.InRange(waited.Elapsed, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(10));
        Assert.True(silent.Killed);
        // hr_core runs, still at work
        var running = Exe();
        running.Init = Answer(HrCore.Status.Running);
        Assert.Equal("hr_core did not answer", HrCore.Start(running, new(0), null, dll, TimeSpan.FromMilliseconds(20)).Refused);

        var gone = Exe();
        gone.Init = (g, _) => (g.Gone, g.ExitCode) = (true, -1073741819); // an access violation
        var log = new LogLines();
        // the reason stays one text, so that refusals group by it; how and when the game ended is its own line
        var ended = HrCore.Start(gone, new(0), log, dll);
        Assert.Equal(new HrCore.Outcome(false, "the game ended while hr_core ran", ExitCode: -1073741819, Ran: ended.Ran), ended);
        Assert.Matches($@"^The game ended while hr_core ran: exit code -1073741819 \(0x{-1073741819:X8}\), \d+ ms after the resume$", Assert.Single(log.Seen));
        Assert.True(gone.Killed);
        // a block that cannot be read in a game that still runs is not called an end
        var unreadable = Exe();
        unreadable.Init = (g, _) => g.Gone = true;
        Assert.Equal("hr_core's status could not be read, the game still runs", HrCore.Start(unreadable, new(0), null, dll).Refused);

        var stuck = Exe();
        stuck.ResumeFails = true;
        Assert.Equal(new HrCore.Outcome(false), HrCore.Start(stuck, new(0), null, dll));
        Assert.True(stuck.Killed);
    }

    // the length and capacity are read from the game's memory: a huge value is capped by the launcher's own report size, never a failed allocation
    [Fact]
    public void AHugeReportLengthIsCappedAtTheReportSize()
    {
        using var dir = new TempDir("hr-core-");
        var game = Exe();
        game.Init = (g, block) =>
        {
            Answer(HrCore.Status.Done, "goose_call\ta\t\n")(g, block);
            g.Poke(block + 388, BitConverter.GetBytes(uint.MaxValue));
            g.Poke(block + HrCore.ReportLenAt, BitConverter.GetBytes(uint.MaxValue));
        };
        var log = new LogLines();
        Assert.Equal(new HrCore.Outcome(true), HrCore.Start(game, new(0), log, Dll(dir)));
        Assert.Equal("The game's goose call patch is applied", log.Seen[0]);
        Assert.False(game.Killed);
    }

    // the content folder of the staging profile is told to hr_core with a flag, and only for that profile
    [Fact]
    public void TheStagingFlagIsSetForTheStagingProfileOnly()
    {
        Assert.Equal(HrCore.Flag.Direct | HrCore.Flag.Compression, GameProcess.Flags(true, false, true, false, false, false, new LauncherProfile(false)));
        Assert.Equal(HrCore.Flag.Direct | HrCore.Flag.Compression | HrCore.Flag.Staging, GameProcess.Flags(true, false, true, false, false, false, new LauncherProfile(true)));
        Assert.Equal(HrCore.Flag.Staging, GameProcess.Flags(false, false, false, false, false, false, new LauncherProfile(true)));
        Assert.Equal(0u, GameProcess.Flags(false, false, false, false, false, false, new LauncherProfile(false)));
        // a profile with a Root (the tests' sandbox) never lets hr_core read the Windows user's folders; the real launcher has none
        Assert.Equal(HrCore.Flag.NoContent, GameProcess.Flags(false, false, false, false, false, false, new LauncherProfile(false, "sandbox")));
        Assert.Equal(HrCore.Flag.NoContent | HrCore.Flag.Staging, GameProcess.Flags(false, false, false, false, false, false, new LauncherProfile(true, "sandbox")));
        Assert.Equal((32u, 64u), (HrCore.Flag.Staging, HrCore.Flag.NoContent));
    }

    static readonly string[] Fixes = ["goose_call", "rabbit_sound", "coat_table", "dog_answer", "cupid_arrow", "built_in_sight", "joint_guard", "empty_fetch", "body_remove", "dog_bird", "dog_in_blind", "dog_refusal", "shot_weapon_name", "box_announce", "item_position", "help_hint", "confirm_score", "predator_self", "carcass_feeding", "rack_draw", "pellet_organs", "hit_part",
        "lodge_join", "lodge_flag", "lodge_far", "lodge_floor", "lodge_visibility", "lodge_recount", "remote_kill", "stuck_death", "spawn_fuel", "tent_lodge_access", "lost_track", "track_jam", "track_pictures", "track_pick", "collectable_pick", "hint_places", "migration_spot", "shot_scale", "small_turns", "file_buffering", "animation_list", "track_fade", "keep_tracks", "trophy_drag", "arrow_bone", "mission_call", "decoy_message", "stand_pickup", "stand_outline", "left_player", "dead_bodies", "sunken_animals", "overheating", "dog_stay", "frameless_start", "day_end", "key_bindings", "decompression", "crash_redirect", "species_slots", "species_kin", "antler_location", "content_folder", "own_texts", "guest_clock", "guest_calls", "caller_sender", "late_pong", "lost_page", "device_lost", "sound_device", "wide_view", "host_answer", "flock_landing", "flock_air", "goose_flocks", "flock_two", "reindeer_herds", "empty_ammo", "screen_ratio", "scope_shape", "scope_frame", "photo_click", "item_sound", "blind_seat", "log_lock", "payload"];

    // the closed part's fixes (hr_core's AWAKE)
    static readonly string[] Closed = [
        "rabbit_sound", "coat_table", "dog_answer", "cupid_arrow", "built_in_sight", "dog_in_blind", "dog_refusal", "help_hint", "confirm_score", "rack_draw", "pellet_organs", "hit_part",
        "lodge_join", "lodge_flag", "lodge_visibility", "spawn_fuel", "tent_lodge_access", "lost_track", "track_jam", "track_pictures", "hint_places", "shot_scale", "small_turns", "decoy_message",
        "stand_outline", "left_player", "overheating", "dog_stay", "frameless_start", "guest_clock", "sound_device", "screen_ratio", "track_pick", "collectable_pick",
        "predator_self", "lodge_recount", "keep_tracks", "dead_bodies", "guest_calls", "flock_air", "goose_flocks", "flock_two", "reindeer_herds",
        "species_slots", "species_kin", "antler_location", "content_folder", "own_texts", "carcass_feeding", "scope_shape", "scope_frame", "photo_click", "item_sound",
    ];
    // of those, the ones hr_core itself says are off where there is no content folder
    static readonly string[] ContentFixes = ["species_slots", "species_kin", "antler_location", "content_folder", "own_texts"];
    static string NotRun(IEnumerable<string> ids) => "These fixes of the game's closed part did not run, so they are not applied: " + string.Join(", ", ids.Select(id => HrCore.PatchNames[id]));
    // the warning of a start not asked for a frameless one, in which the fixes in `ran` reported
    static string ClosedDidNotRun(params string[] ran) => NotRun(Closed.Where(id => id != "frameless_start" && !ran.Contains(id)));

    static (List<string> Lines, List<LogLevel> Levels, HrCore.Outcome Outcome) Logged(string report)
    {
        using var dir = new TempDir("hr-core-");
        var game = Exe();
        game.Init = Answer(HrCore.Status.Done, report);
        var log = new LogLines();
        var outcome = HrCore.Start(game, new(HrCore.Flag.Direct | HrCore.Flag.ReporterOff, Canonical, Host), log, Dll(dir));
        Assert.True(outcome.Resumed);
        // after the report's lines, once: how long hr_core took
        Assert.Matches(@"^hr_core answered after \d+ ms$", log.Seen[^1]);
        Assert.Equal(LogLevel.Information, log.Levels[^1]);
        return (log.Seen.SkipLast(1).ToList(), log.Levels.SkipLast(1).ToList(), outcome);
    }

    // the report becomes the lines launcher.log had when the launcher applied each fix itself, in the report's order
    [Fact]
    public void TheReportIsLoggedAsEachFixLoggedIt()
    {
        var (applied, levels, outcome) = Logged("host_patch\ta\t\n" + string.Concat(Fixes.Select(id => $"{id}\ta\t\n")));
        Assert.Equal([
            "The game's goose call patch is applied", "The game's rabbit sound patch is applied", "The game's coat table patch is applied", "The game's dog answer patch is applied", "The game's Cupid arrow patch is applied", "The game's built-in sight patch is applied", "The game's joint guard is applied",
            "The game's empty fetch patch is applied", "The game's body remove guard is applied", "The game's dog bird patch is applied", "The game's dog in blind patch is applied", "The game's dog refusal patch is applied", "The game's shot weapon name patch is applied", "The game's added items patch is applied", "The game's item position guard is applied", "The game's help hint patch is applied", "The game's confirm kill score patch is applied", "The game's own-predator patch is applied", "The game's carcass feeding patch is applied",
            "The game's antler build patch is applied", "The game's pellet organ patch is applied", "The game's hit body part patch is applied", "The game's lodge join patch is applied", "The game's lodge mark patch is applied", "The game's far lodge patch is applied", "The game's lodge floor patch is applied",
            "The game's lodge visibility patch is applied", "The game's lodge recount patch is applied", "The game's remote kill patch is applied", "The game's stuck death patch is applied", "The game's spawn fuel patch is applied", "The game's tent lodge access patch is applied", "The game's lost track patch is applied", "The game's track jam patch is applied", "The game's track pictures patch is applied", "The game's track pick patch is applied", "The game's collectable pick patch is applied", "The game's hint places patch is applied", "The game's migration spot patch is applied", "The game's screenshot size patch is applied", "The game's small turns patch is applied", "The game's file buffering patch is applied", "The game's animation list patch is applied", "The game's track fade patch is applied", "The game's kept tracks patch is applied", "The game's trophy drag guard is applied", "The game's arrow bone guard is applied", "The game's mission call guard is applied", "The game's decoy message patch is applied", "The game's stand pick-up patch is applied", "The game's stand outline patch is applied", "The game's left player patch is applied", "The game's dead animal patch is applied", "The game's sunken animal patch is applied", "The game's overheating patch is applied", "The game's dog stay patch is applied",
            "The game's frameless start patch is applied", "The game's end of day patch is applied", "The game's key binding patch is applied", "The game's decompression patch is applied", "The game's crash reporter is redirected to " + Host, "The game's species slots patch is applied", "The game's species kin patch is applied", "The game's antler location patch is applied", "The game's content folder patch is applied", "The game's own texts patch is applied", "The game's guest clock patch is applied", "The game's guest calls patch is applied", "The game's unknown caller patch is applied", "The game's late answer patch is applied", "The game's missed reconnect patch is applied", "The game's lost device patch is applied", "The game's sound device patch is applied", "The game's wide view patch is applied", "The game's host answer patch is applied", "The game's flock landing patch is applied", "The game's flock air patch is applied", "The game's goose flocks patch is applied", "The game's second flock patch is applied", "The game's reindeer herds patch is applied", "The game's empty ammo patch is applied", "The game's screen ratio patch is applied", "The game's scope shape patch is applied", "The game's scope frame patch is applied", "The game's photo click patch is applied", "The game's item sound patch is applied", "The game's blind seat patch is applied", "The game's log lock is applied",
            "The game's payload is started"], applied);
        Assert.All(levels, l => Assert.Equal(LogLevel.Information, l));
        Assert.Equal(new HrCore.Outcome(true, null, true, true, Part: "started"), outcome);

        var (refused, refusedLevels, refusedOutcome) = Logged(string.Concat(Fixes.Select(id => $"{id}\tn\tno {id}\n")));
        const string Without = ", the game starts without it: ";
        Assert.Equal([
            "The game's goose call patch is not applied" + Without + "no goose_call", "The game's rabbit sound patch is not applied" + Without + "no rabbit_sound", "The game's coat table patch is not applied" + Without + "no coat_table",
            "The game's dog answer patch is not applied" + Without + "no dog_answer", "The game's Cupid arrow patch is not applied" + Without + "no cupid_arrow", "The game's built-in sight patch is not applied" + Without + "no built_in_sight", "The game's joint guard is not applied" + Without + "no joint_guard", "The game's empty fetch patch is not applied" + Without + "no empty_fetch", "The game's body remove guard is not applied" + Without + "no body_remove", "The game's dog bird patch is not applied" + Without + "no dog_bird", "The game's dog in blind patch is not applied" + Without + "no dog_in_blind", "The game's dog refusal patch is not applied" + Without + "no dog_refusal",
            "The game's shot weapon name patch is not applied" + Without + "no shot_weapon_name", "The game's added items patch is not applied" + Without + "no box_announce", "The game's item position guard is not applied" + Without + "no item_position", "The game's help hint patch is not applied" + Without + "no help_hint", "The game's confirm kill score patch is not applied" + Without + "no confirm_score",
            "The game's own-predator patch is not applied" + Without + "no predator_self", "The game's carcass feeding patch is not applied" + Without + "no carcass_feeding", "The game's antler build patch is not applied" + Without + "no rack_draw", "The game's pellet organ patch is not applied" + Without + "no pellet_organs", "The game's hit body part patch is not applied: no hit_part",
            "The game's lodge join patch is not applied" + Without + "no lodge_join", "The game's lodge mark patch is not applied" + Without + "no lodge_flag", "The game's far lodge patch is not applied: no lodge_far", "The game's lodge floor patch is not applied: no lodge_floor",
            "The game's lodge visibility patch is not applied: no lodge_visibility", "The game's lodge recount patch is not applied" + Without + "no lodge_recount", "The game's remote kill patch is not applied" + Without + "no remote_kill", "The game's stuck death patch is not applied" + Without + "no stuck_death",
            "The game's spawn fuel patch is not applied" + Without + "no spawn_fuel", "The game's tent lodge access patch is not applied" + Without + "no tent_lodge_access", "The game's lost track patch is not applied" + Without + "no lost_track", "The game's track jam patch is not applied" + Without + "no track_jam", "The game's track pictures patch is not applied" + Without + "no track_pictures", "The game's track pick patch is not fully applied: no track_pick", "The game's collectable pick patch is not fully applied: no collectable_pick", "The game's hint places patch is not fully applied: no hint_places", "The game's migration spot patch is not applied" + Without + "no migration_spot", "The game's screenshot size patch is not applied" + Without + "no shot_scale", "The game's small turns patch is not applied" + Without + "no small_turns", "The game's file buffering patch is not applied" + Without + "no file_buffering", "The game's animation list patch is not fully applied: no animation_list", "The game's track fade patch is not applied" + Without + "no track_fade", "The game's kept tracks patch is not applied" + Without + "no keep_tracks", "The game's trophy drag guard is not applied" + Without + "no trophy_drag", "The game's arrow bone guard is not applied" + Without + "no arrow_bone", "The game's mission call guard is not fully applied: no mission_call", "The game's decoy message patch is not fully applied: no decoy_message", "The game's stand pick-up patch is not applied" + Without + "no stand_pickup", "The game's stand outline patch is not applied" + Without + "no stand_outline", "The game's left player patch is not applied" + Without + "no left_player", "The game's dead animal patch is not applied" + Without + "no dead_bodies", "The game's sunken animal patch is not applied" + Without + "no sunken_animals", "The game's overheating patch is not applied" + Without + "no overheating", "The game's dog stay patch is not applied" + Without + "no dog_stay",
            "The game's frameless start patch is not applied, the window is made borderless after it opens: no frameless_start",
            "The game's end of day patch is not applied: no day_end",
            "The game's key binding patch is not applied, the game starts anyway (each template keeps its length, a template written calls the pages' callback object, one not written does nothing as before): no key_bindings",
            "The game's decompression patch is not applied" + Without + "no decompression", "The game's crash reporter stays off, the game starts as it is: no crash_redirect", "The game's species slots patch is not applied, the game starts without the content folder: no species_slots",
            "The game's species kin patch is not applied, the game starts without the content folder: no species_kin", "The game's antler location patch is not applied, the game starts without the content folder: no antler_location", "The game's content folder patch is not applied" + Without + "no content_folder", "The game's own texts patch is not applied" + Without + "no own_texts", "The game's guest clock patch is not applied" + Without + "no guest_clock", "The game's guest calls patch is not applied" + Without + "no guest_calls", "The game's unknown caller patch is not applied" + Without + "no caller_sender", "The game's late answer patch is not applied" + Without + "no late_pong", "The game's missed reconnect patch is not applied" + Without + "no lost_page", "The game's lost device patch is not applied" + Without + "no device_lost", "The game's sound device patch is not applied" + Without + "no sound_device", "The game's wide view patch is not applied" + Without + "no wide_view", "The game's host answer patch is not applied" + Without + "no host_answer", "The game's flock landing patch is not applied" + Without + "no flock_landing", "The game's flock air patch is not applied" + Without + "no flock_air", "The game's goose flocks patch is not applied" + Without + "no goose_flocks", "The game's second flock patch is not applied" + Without + "no flock_two", "The game's reindeer herds patch is not applied" + Without + "no reindeer_herds", "The game's empty ammo patch is not applied" + Without + "no empty_ammo", "The game's screen ratio patch is not applied" + Without + "no screen_ratio", "The game's scope shape patch is not applied" + Without + "no scope_shape", "The game's scope frame patch is not applied" + Without + "no scope_frame", "The game's photo click patch is not applied" + Without + "no photo_click", "The game's item sound patch is not applied" + Without + "no item_sound", "The game's blind seat patch is not applied" + Without + "no blind_seat", "The game's log lock is not applied" + Without + "no log_lock",
            "The game's payload is not started" + Without + "no payload"], refused);
        Assert.All(refusedLevels, l => Assert.Equal(LogLevel.Warning, l));
        Assert.Equal(new HrCore.Outcome(true, null, false, false, Part: ""), refusedOutcome);

        // the decompression switch off; no payload; no crash reporter's redirect tried; one lodge patch missing
        var (off, _, offOutcome) = Logged("file_buffering\to\t\ndecompression\to\t\nspecies_slots\to\t\nspecies_kin\to\t\nantler_location\to\t\ncontent_folder\to\t\nown_texts\to\t\nlodge_join\ta\t\nlodge_flag\ta\t\nlodge_far\tn\tcheck 6 holds other values\n");
        Assert.Equal(["The game's file buffering patch is off (the drives do not need it)", "The game's decompression patch is off (server)", "The game's content folder patch is off (no content folder)", "The game's lodge join patch is applied", "The game's lodge mark patch is applied", "The game's far lodge patch is not applied: check 6 holds other values", ClosedDidNotRun(["lodge_join", "lodge_flag", .. ContentFixes])], off);
        Assert.Equal(new HrCore.Outcome(true), offOutcome);

        // no line of any of the closed part's fixes: it did not run, and one line names them
        var (without, _, _) = Logged("lodge_far\ta\t\n");
        Assert.Equal(["The game's far lodge patch is applied", ClosedDidNotRun()], without);
    }

    // a closed file of version 2 runs and holds two fixes: every other one is named. One that holds them all leaves nothing to say
    [Fact]
    public void TheFixesAClosedFileThatRanDoesNotHoldAreNamed()
    {
        static string Ran(IEnumerable<string> ids) => "closed\ta\t\n" + string.Concat(ids.Select(id => $"{id}\ta\t\n"));
        var (old, _, _) = Logged(Ran(["track_pick", "collectable_pick"]));
        Assert.Equal(ClosedDidNotRun("track_pick", "collectable_pick"), old[^1]);

        // the frameless start's fix is not asked of this start, so a whole file does not report it
        var (whole, levels, _) = Logged(Ran(Closed.Where(id => id != "frameless_start")));
        Assert.DoesNotContain(LogLevel.Warning, levels);
        Assert.DoesNotContain(whole, l => l.Contains("did not run"));
    }

    // a game with a content folder to mount says whether it has the three species fixes and the mounted folder, once, after the report and before `go`: any of the four missing and it says no; without a content folder it says nothing.
    // The four are the closed part's: a report with no line for them is a no as well (the file is not there, is not loaded, or this is the start again after it crashed or hung the first), and where there is no folder hr_core says off itself
    [Theory]
    [InlineData("species_slots\ta\t\nspecies_kin\ta\t\nantler_location\ta\t\ncontent_folder\ta\t\n", true)]
    [InlineData("species_slots\tn\tx\nspecies_kin\tn\ty\nantler_location\tn\ty\ncontent_folder\tn\tz\n", false)]
    [InlineData("species_slots\ta\t\nspecies_kin\tn\ty\nantler_location\tn\ty\ncontent_folder\tn\tz\n", false)]
    [InlineData("species_slots\ta\t\nspecies_kin\ta\t\nantler_location\tn\ty\ncontent_folder\tn\tz\n", false)]
    [InlineData("species_slots\ta\t\nspecies_kin\ta\t\nantler_location\ta\t\ncontent_folder\tn\tz\n", false)]
    [InlineData("species_slots\to\t\nspecies_kin\to\t\nantler_location\to\t\ncontent_folder\tn\tno short name\n", false)]
    [InlineData("species_slots\to\t\nspecies_kin\to\t\nantler_location\to\t\ncontent_folder\to\t\n", null)]
    [InlineData("species_slots\to\t\nspecies_kin\to\t\nantler_location\to\t\ncontent_folder\to\t\nown_texts\to\t\nclosed\to\t\n", null)]
    [InlineData("lodge_join\ta\t\nclosed\to\t\n", false)] // the closed file is not there
    [InlineData("lodge_join\ta\t\nclosed\tn\tit is build 1, not 2\n", false)] // it did not load
    [InlineData("lodge_join\ta\t\n", false)] // not asked to load it: after a crash or hang, and in a start that leaves it out
    public void AGameWithAContentFolderSaysWhetherItHasTheSpeciesFixesBeforeGo(string report, bool? said)
    {
        using var dir = new TempDir("hr-core-");
        var game = Exe();
        game.Init = Answer(HrCore.Status.Done, report);
        var calls = new List<(bool Ok, uint Go)>();
        var launch = new GameLaunch("game://x", SpeciesReport: ok => { calls.Add((ok, game.U32(game.Block + HrCore.GoAt))); return SpeciesVerdict.Run; });
        var outcome = HrCore.Start(game, new(HrCore.Flag.Direct, Canonical, Host, launch), new LogLines(), Dll(dir));
        Assert.True(outcome.Resumed);
        Assert.Equal(1u, game.U32(game.Block + HrCore.GoAt));
        // asked once with the answer, while `go` was still 0: the game had not run its own code
        Assert.Equal(said is { } ok ? [(ok, 0u)] : [], calls);
    }

    // the report says the game must not run (a join the server would refuse at its connect): it is ended before `go`, and the refusal is the species one
    [Fact]
    public void AGameTheSpeciesReportRefusesIsEndedBeforeGo()
    {
        using var dir = new TempDir("hr-core-");
        var game = Exe();
        game.Init = Answer(HrCore.Status.Done, "species_slots\tn\tx\nspecies_kin\tn\ty\nantler_location\tn\ty\ncontent_folder\tn\tz\n");
        var launch = new GameLaunch("game://x", SpeciesReport: ok => ok ? SpeciesVerdict.Run : SpeciesVerdict.FixesFailed);
        var outcome = HrCore.Start(game, new(HrCore.Flag.Direct, Canonical, Host, launch), new LogLines(), Dll(dir));
        Assert.Equal(new HrCore.Outcome(false, HrCore.SpeciesRefused), outcome);
        Assert.DoesNotContain(game.Writes, w => w.Address == game.Block + HrCore.GoAt);
    }

    // the fixes are applied but the server did not take the report: the game is ended before `go` with its own refusal, not the fixes' one
    [Fact]
    public void AGameWhoseReportTheServerDidNotTakeIsEndedBeforeGoWithItsOwnRefusal()
    {
        using var dir = new TempDir("hr-core-");
        var game = Exe();
        game.Init = Answer(HrCore.Status.Done, "species_slots\ta\t\nspecies_kin\ta\t\nantler_location\ta\t\ncontent_folder\ta\t\n");
        var launch = new GameLaunch("game://x", SpeciesReport: _ => SpeciesVerdict.NotConfirmed);
        var outcome = HrCore.Start(game, new(HrCore.Flag.Direct, Canonical, Host, launch), new LogLines(), Dll(dir));
        Assert.Equal(new HrCore.Outcome(false, HrCore.SpeciesUnconfirmed), outcome);
        Assert.NotEqual(HrCore.SpeciesRefused, HrCore.SpeciesUnconfirmed);
        Assert.DoesNotContain(game.Writes, w => w.Address == game.Block + HrCore.GoAt);
    }

    // the server's optional part of a start, as the report to the server names it (#2780): from hr_core's own words for it
    [Theory]
    [InlineData("payload\ta\t\n", "started")]
    [InlineData("payload\tn\tbad signature\n", "signature")]
    [InlineData("payload\tn\texpired\n", "expired")]
    [InlineData("payload\tn\tfor another exe\n", "other_exe")]
    [InlineData("payload\tn\tthe payload could not be mapped\n", "no_memory")]
    [InlineData("payload\tn\tthe payload did not start (code 4294967295)\n", "4294967295")]
    [InlineData("payload\tn\tnot a payload\n", "")] // did not run, no word for why
    [InlineData("lodge_join\ta\t\n", null)] // none handed over
    public void TheStartSaysHowTheServersOptionalPartDid(string report, string? part) => Assert.Equal(part, Logged(report).Outcome.Part);

    // the mapping hangs on hr_core's sentences: one that is reworded there must fail here, not silently lose the value
    [Theory]
    [InlineData("\"bad signature\"", "bad signature", "signature")]
    [InlineData("\"expired\"", "expired", "expired")]
    [InlineData("\"for another exe\"", "for another exe", "other_exe")]
    [InlineData("\"the payload could not be mapped\"", "the payload could not be mapped", "no_memory")]
    [InlineData("\"the payload did not start (code {code})\"", "the payload did not start (code 7)", "7")]
    public void TheSentencesTheLauncherReadsAreTheOnesHrCoreWrites(string inSource, string why, string part)
    {
        Assert.Contains(inSource, File.ReadAllText(Repo.Path("native", "hr_core", "src", "payload.rs")), StringComparison.Ordinal);
        Assert.Equal(part, HrCore.PartOf('n', why));
    }

    // #2781: asked only when the optional part did not run, before go; a "no" ends the game that never went on
    [Theory]
    [InlineData("payload\tn\texpired\n", false, 1)]
    [InlineData("payload\tn\texpired\n", true, 1)]
    [InlineData("payload\ta\t\n", false, 0)]
    [InlineData("", false, 0)]
    public void AGameWhosePartDidNotRunGoesOnOnlyIfTheAnswerSaysSo(string report, bool goesOn, int asks)
    {
        using var dir = new TempDir("hr-core-");
        var game = Exe();
        game.Init = Answer(HrCore.Status.Done, report);
        var asked = 0;
        var launch = new GameLaunch("game://x", PartMissing: () => { asked++; Assert.DoesNotContain(game.Writes, w => w.Address == game.Block + HrCore.GoAt); return goesOn; });
        var outcome = HrCore.Start(game, new(HrCore.Flag.Direct, Canonical, Host, launch), new LogLines(), Dll(dir));
        var ran = asks == 0 || goesOn;
        Assert.Equal((asks, ran, ran ? null : HrCore.Declined, !ran), (asked, outcome.Resumed, outcome.Refused, game.Killed));
        Assert.Equal(ran, game.Writes.Any(w => w.Address == game.Block + HrCore.GoAt));
    }

    // a payload that finds the game changed ends the start with the text of a copy the launcher does not know, logged and recorded without blame and without a report; the start hands its launch and the server's time down
    [Fact]
    public void ATamperedDirectStartFailsAsAnUnknownCopyAndTheStartGetsTheLaunchAndTheServersTime()
    {
        using var dir = new TempDir("hr-core-");
        var exe = Path.Combine(dir.Path, "client.exe");
        File.WriteAllText(exe, "");
        var history = new RunHistory(Path.Combine(dir.Path, "runs.json"));
        var clock = new ServerClock();
        using (var answer = new HttpResponseMessage()) { answer.Headers.Date = DateTimeOffset.UtcNow.AddHours(-1); clock.Observe(answer); }
        var launch = new GameLaunch("srv://x", new byte[16], "launch-1", [9]);
        var starts = new List<(GameLaunch Launch, long Now)>();
        LauncherBridge Bridge(ServerClock? c, GameStart start) => new(() => new(dir.Path, exe), new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), _ => false, _ => throw new InvalidOperationException("every start is direct"),
            LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), history: history, startWithSteam: () => false, clock: c, direct: new(new Prefs { DirectHost = Host }, () => { }, Canonical, _ => KnownExe.Sha256),
            startDirect: (_, host, l, now) => { Assert.Equal(Host, host); starts.Add((l, now)); return start; });

        Assert.Equal("Launch.UnknownGame", Bridge(clock, new(null, Tampered: true)).StartGame(launch).Error);
        var (passed, time) = Assert.Single(starts);
        Assert.Same(launch, passed);
        Assert.InRange(time, DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds() - 5, DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds() + 5);
        var run = Assert.Single(history.Load());
        Assert.Equal(("direct", "tampered", false), (run.Connection, run.HostPatch, run.WindowSeen));

        // without a measured clock the time is 0
        starts.Clear();
        Assert.Equal("Launch.Unsupported", Bridge(null, new(null, "place 3 holds other values")).StartGame(launch).Error);
        Assert.Equal(0, Assert.Single(starts).Now);
    }

    static void Say(Game game, uint status) => game.Poke(game.Block + HrCore.StatusAt, BitConverter.GetBytes(status));

    // the closed part's two marks are answered in turn, then the report's `go`: a game that ends or stops answering between them did so in the closed part, one that ends after them did not, and the closed part's time is not hr_core's
    [Theory]
    [InlineData("runs", "Ran", null, "2 3 1")]
    [InlineData("takes longer than hr_core may", "Ran", null, "2 3 1")]
    [InlineData("could not be loaded", "LoadFailed", "Windows error 1114", "2 3 1")]
    [InlineData("is not there", "Missing", null, "2 3 1")]
    [InlineData("crashes", "Crashed", null, "2")]
    [InlineData("stops answering reads, without an exit code", "Crashed", null, "2")]
    [InlineData("hangs", "Hung", null, "2")]
    [InlineData("the game dies after it", null, null, "2 3")]
    public void AStartKnowsHowTheClosedPartDidAlsoWhenItTookTheGameWithIt(string part, string? state, string? why, string gos)
    {
        using var dir = new TempDir("hr-core-closed-");
        var game = Exe();
        var said = new List<uint>();
        var line = part switch { "could not be loaded" => "closed\tn\tWindows error 1114\n", "is not there" => "closed\to\t\n", _ => "closed\ta\t\n" };
        game.Init = (g, _) => Say(g, HrCore.Status.Closed);
        void Dies(Game g) => (g.Gone, g.ExitCode) = (true, unchecked((int)3221225477u));
        game.OnGo = (g, go) =>
        {
            said.Add(go);
            if (go == HrCore.Go.ClosedSeen)
            {
                if (part == "crashes") Dies(g);
                else if (part == "stops answering reads, without an exit code") g.Gone = true;
                else if (part == "takes longer than hr_core may") _ = Task.Delay(400, TestContext.Current.CancellationToken).ContinueWith(_ => Say(g, HrCore.Status.ClosedEnded), TaskScheduler.Default);
                else if (part != "hangs") Say(g, HrCore.Status.ClosedEnded);
            }
            else if (go == HrCore.Go.ClosedEndedSeen)
            {
                if (part == "the game dies after it") Dies(g);
                else Answer(HrCore.Status.Done, line)(g, g.Block);
            }
        };
        var log = new LogLines();
        var outcome = HrCore.Start(game, new(HrCore.Flag.Direct | HrCore.Flag.Closed, Canonical, Host), log, Dll(dir), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(part == "hangs" ? 0.2 : 5));

        var ran = state is "Ran" or "LoadFailed" or "Missing";
        Assert.Equal(ran, outcome.Resumed);
        Assert.Equal(!ran, game.Killed);
        Assert.Equal((state, why), (outcome.Closed?.State.ToString(), outcome.Closed?.Why));
        Assert.Equal(gos, string.Join(' ', said));
        // the log says it in one line, and never as a refusal of the host patch
        if (outcome.Closed is { } closed)
        {
            var lines = new LogLines();
            HrCore.TellClosed(lines, closed);
            Assert.Single(log.Seen, l => l == lines.Seen.Single());
        }
        Assert.DoesNotContain(log.Seen, l => l.Contains("host patch"));
    }

    // a crash or hang of the closed part says how far it came, in the log and in the words the problem report takes: read while the game lived, and after a crash without a guess at the next fix
    [Theory]
    [InlineData("hangs", "", "hung (no fix had reported, running or next: rabbit_sound)")]
    [InlineData("hangs", "rabbit_sound\ta\t\ncoat_table\tn\tx\n", "hung (last fix reported: coat_table, running or next: dog_answer)")]
    [InlineData("hangs", "dog_stay\ts\t\n", "hung (last fix reported: dog_stay, running or next: guest_clock)")] // no frameless start asked, so none runs
    [InlineData("hangs", "item_sound\ta\t\n", "hung (last fix reported: item_sound)")]
    [InlineData("crashes", "rabbit_sound\ta\t\ncoat_table\ta\t\n", "crashed (last fix seen reported: coat_table)")]
    [InlineData("crashes", "", "crashed")]
    public void ACrashOrHangOfTheClosedPartSaysHowFarItCame(string part, string report, string said)
    {
        using var dir = new TempDir("hr-core-closed-");
        var game = Exe();
        game.Init = (g, _) => Say(g, HrCore.Status.Closed);
        game.OnGo = (g, go) =>
        {
            Answer(HrCore.Status.Closed, "host_patch\ta\t\n" + report)(g, g.Block);
            if (part == "crashes") _ = Task.Delay(300, TestContext.Current.CancellationToken).ContinueWith(_ => (g.Gone, g.ExitCode) = (true, unchecked((int)3221225477u)), TaskScheduler.Default);
        };
        var log = new LogLines();
        var outcome = HrCore.Start(game, new(HrCore.Flag.Direct | HrCore.Flag.Closed, Canonical, Host), log, Dll(dir), closedWithin: TimeSpan.FromSeconds(part == "hangs" ? 0.3 : 10));

        Assert.Equal(said, HrCore.Describe(outcome.Closed!));
        var where = said.IndexOf(' ') is var at and >= 0 ? said[at..] : "";
        Assert.Single(log.Seen, l => l.Contains("closed fixes part") && l.EndsWith("ended" + where, StringComparison.Ordinal));
    }

    // #1836: every name of skip_patches is one the real DLL leaves out, and the log says so
    [Fact]
    public void TheRealDllLeavesOutEveryPatchTheSettingNamesAndTheLogSaysWhich()
    {
        var release = Repo.Path("native", "target", "i686-pc-windows-msvc", "release");
        using var dir = new TempDir("hr-core-skip-");
        var log = new LogLines();
        var game = SuspendedProcess.Create(new(Path.Combine(release, "hr_core_probe.exe")) { WorkingDirectory = dir.Path }, log)!;
        var outcome = HrCore.Start(game, new(HrCore.Flag.Frameless | HrCore.Flag.NoDayEnd | HrCore.Flag.NoContent, Skip: [.. HrCore.PatchNames.Keys]), log, Path.Combine(release, "hr_core.dll"));
        Assert.True(outcome.Resumed);
        using (var started = game.Started())
        {
            for (var waited = Stopwatch.StartNew(); started.ExitCode() is null && waited.Elapsed < TimeSpan.FromSeconds(30);) Thread.Sleep(10);
            Assert.Equal(0, started.ExitCode());
        }
        Assert.Contains("The game's log lock is not applied (skipped by the player's setting)", log.Seen);
        Assert.Contains("The game's goose call patch is not applied (skipped by the player's setting)", log.Seen);
        // every patch this start would look at is skipped: none failed, none unknown (the content folder's five say off without a folder)
        Assert.DoesNotContain(log.Seen, l => l.Contains("is not applied,", StringComparison.Ordinal) || l.Contains("does not know", StringComparison.Ordinal));
        // the closed part's, which this start has none of: the log says so in one line
        string[] notThisStart = ["host_patch", "key_bindings", "decompression", "crash_redirect", "species_slots", "species_kin", "antler_location", "content_folder", "own_texts", .. Closed];
        Assert.Single(log.Seen, l => l == NotRun(Closed.Except(ContentFixes)));
        Assert.All(HrCore.PatchNames.Where(p => !notThisStart.Contains(p.Key)), p => Assert.Contains($"The game's {p.Value} is not applied (skipped by the player's setting)", log.Seen));
    }

    // the real DLL in a real process: the probe exits 0 only when hr_core was loaded before its own code ran; a refused start is ended before the probe's code runs (it never creates its file)
    [Fact]
    public void TheProbeRunsAfterHrCoreAndARefusedStartNeverRunsIt()
    {
        var release = Repo.Path("native", "target", "i686-pc-windows-msvc", "release");
        var (probe, dll) = (Path.Combine(release, "hr_core_probe.exe"), Path.Combine(release, "hr_core.dll"));
        using var dir = new TempDir("hr-core-probe-");
        var marker = Path.Combine(dir.Path, "ran");
        // the sandbox profile (Root set) tells hr_core not to look at the Windows user's content folder (#1833)
        ProcessStartInfo Info() => new(probe, $"\"{marker}\"") { WorkingDirectory = dir.Path };
        Assert.NotNull(HrCore.ExportRva(dll, "init"));

        var log = new LogLines();
        var game = SuspendedProcess.Create(Info(), log)!;
        var outcome = GameProcess.Patch(game, null, log, dll: dll);
        Assert.Null(outcome.Refused);
        Assert.True(outcome.Resumed);
        using (var started = game.Started())
        {
            for (var waited = Stopwatch.StartNew(); started.ExitCode() is null && waited.Elapsed < TimeSpan.FromSeconds(30);) Thread.Sleep(10);
            Assert.Equal(0, started.ExitCode());
        }
        Assert.True(File.Exists(marker));
        Assert.Contains(log.Seen, l => l.StartsWith("The game's log lock is ", StringComparison.Ordinal));

        File.Delete(marker);
        var direct = SuspendedProcess.Create(Info(), log)!;
        outcome = GameProcess.Patch(direct, (Canonical, Host), log, dll: dll);
        Assert.False(outcome.Resumed);
        Assert.Equal("the game's built-in host name is not game_web_host", outcome.Refused);
        Thread.Sleep(200);
        Assert.False(File.Exists(marker));
    }
}
