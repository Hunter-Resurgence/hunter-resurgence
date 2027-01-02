using System.Buffers.Binary;
using System.Text;
using Resurgence.Launcher;
using Resurgence.Services;

namespace Resurgence.Tests.LauncherApp;

/// <summary>What the launcher reads from Steam's files about a game it did not find, on made-up Steam folders (docs/launcher.md#install-with-steam).</summary>
public sealed class SteamGameFilesTests : IDisposable
{
    const string App = "4711";
    const uint Me = 12345, Other = 67890, Game = 7;

    readonly TempDir temp = new("resurgence-test-");
    string Root => temp.Path;
    public void Dispose() => temp.Dispose();

    SteamGameState Read(uint account = Me) => new SteamGameFiles().Read(Root, App, account);

    // one licence of the list: package, flags, owner (null: the account itself), minute limit
    sealed record L(uint Package, ulong Flags = 512, uint? Owner = null, ulong Minutes = 0);

    // package 0 is on every list; 7 is the game's
    void Licences(uint account, params L[] licences)
    {
        var body = new List<byte>();
        Field(body, 1, 1);
        foreach (var l in (L[])[new(0), .. licences])
        {
            var one = new List<byte>();
            Field(one, 1, l.Package);
            Field(one, 4, l.Minutes);
            Field(one, 7, l.Flags);
            Field(one, 12, l.Owner ?? account);
            Varint(body, 2 << 3 | 2);
            Varint(body, (ulong)one.Count);
            body.AddRange(one);
        }
        var crc = uint.MaxValue;
        foreach (var x in body)
        {
            crc ^= x;
            for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ (3988292384 & (0u - (crc & 1)));
        }
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tail, ~crc);
        body.AddRange(tail);
        var random = new SteamGameFiles.ValveRandom((int)account);
        Put($@"userdata\{account}\config\licensecache", body.Select(b => (byte)(b ^ random.Next(32, 126))).ToArray());

        static void Varint(List<byte> to, ulong v)
        {
            for (; v > 127; v >>= 7) to.Add((byte)(v | 128));
            to.Add((byte)v);
        }
        static void Field(List<byte> to, int field, ulong v) { Varint(to, (ulong)field << 3); Varint(to, v); }
    }

    // packageinfo.vdf: each package with its app ids
    void Packages(uint magic = 106321192, params (uint Id, int[] Apps)[] packages)
    {
        var s = new MemoryStream();
        var w = new BinaryWriter(s);
        w.Write(magic);
        w.Write(1);
        foreach (var (id, apps) in packages.Prepend((0u, new[] { 5, 7 })))
        {
            w.Write(id);
            w.Write(new byte[magic == 106321191 ? 24 : 32]); // SHA-1, change number, token
            Open("0");
            w.Write((byte)2); Name("packageid"); w.Write(id);
            Open("appids");
            for (var i = 0; i < apps.Length; i++) { w.Write((byte)2); Name($"{i}"); w.Write(apps[i]); }
            w.Write((byte)8);
            w.Write((byte)8);
            w.Write((byte)8);
        }
        w.Write(uint.MaxValue);
        Put(@"appcache\packageinfo.vdf", s.ToArray());

        void Name(string n) { w.Write(Encoding.UTF8.GetBytes(n)); w.Write((byte)0); }
        void Open(string n) { w.Write((byte)0); Name(n); }
    }

    void Manifest(int flags, string? library = null) => Put(Path.Combine(library ?? "", "steamapps", $"appmanifest_{App}.acf"), Encoding.UTF8.GetBytes($"\"AppState\"\n{{\n\t\"appid\"\t\t\"{App}\"\n\t\"StateFlags\"\t\t\"{flags}\"\n}}\n"));

    void Put(string path, byte[] data)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
    }

    [Theory]
    [InlineData(106321191u)]
    [InlineData(106321192u)]
    public void AnAccountWithAndWithoutTheGame(uint magic)
    {
        Packages(magic, (Game, [4711]), (8, [99]));
        Licences(Me, new L(8), new L(Game));
        Assert.Equal(SteamGameState.Owned, Read());
        Licences(Me, new L(8));
        Assert.Equal(SteamGameState.NotOwned, Read());
    }

    [Theory]
    [InlineData(2)]        // update required, not started
    [InlineData(1026)]     // started
    [InlineData(514)]      // paused
    [InlineData(1048578)]  // downloading
    [InlineData(4194304)]  // committing
    public void AManifestSteamIsStillWorkingOnSaysDownloadingWhoeverIsSignedIn(int flags)
    {
        Manifest(flags);
        Assert.Equal(SteamGameState.Downloading, Read());
        Assert.Equal(SteamGameState.Downloading, Read(account: 0));
    }

    [Fact]
    public void TheDownloadInASecondLibraryIsSeen()
    {
        var other = Path.Combine(Root, "Other Library");
        Put(@"steamapps\libraryfolders.vdf", Encoding.UTF8.GetBytes($$"""
            "libraryfolders" { "1" { "path" "{{other.Replace(@"\", @"\\")}}" "apps" { "{{App}}" "1" } } }
            """));
        Packages(packages: (Game, [4711]));
        Licences(Me, new L(Game));
        Assert.Equal(SteamGameState.Unknown, Read()); // Steam's list names the game, its drive is not there
        Manifest(1026, other);
        Assert.Equal(SteamGameState.Downloading, Read());
    }

    [Fact]
    public void SteamBelievingTheGameIsInstalledSaysNothingAndAnUninstalledEntryLeavesItToTheLicence()
    {
        Packages(packages: (Game, [4711]));
        Licences(Me, new L(Game));
        Manifest(4);
        Assert.Equal(SteamGameState.Unknown, Read());
        Manifest(1);
        Assert.Equal(SteamGameState.Owned, Read());
    }

    [Fact]
    public void OnlyTheSignedInAccountsListCounts()
    {
        Packages(packages: (Game, [4711]));
        Licences(Me);
        Licences(Other, new L(Game));
        Assert.Equal(SteamGameState.NotOwned, Read(Me));
        Assert.Equal(SteamGameState.Owned, Read(Other));
        Assert.Equal(SteamGameState.Unknown, Read(account: 0)); // Steam closed, or never signed in
        Assert.Equal(SteamGameState.Unknown, Read(account: 555)); // no list of that account yet
        File.Copy(Path.Combine(Root, "userdata", $"{Me}", "config", "licensecache"), Path.Combine(Root, "userdata", $"{Other}", "config", "licensecache"), true);
        Assert.Equal(SteamGameState.Unknown, Read(Other)); // another account's file does not check out
    }

    [Theory]
    [InlineData(512UL | 8, null, 0UL)]   // expired
    [InlineData(32UL, null, 0UL)]        // cancelled
    [InlineData(512UL, Other, 0UL)]      // borrowed
    [InlineData(512UL, null, 60UL)]      // timed
    public void ALicenceThatMayNotCountIsNeither(ulong flags, uint? owner, ulong minutes)
    {
        Packages(packages: (Game, [4711]));
        Licences(Me, new L(Game, flags, owner, minutes));
        Assert.Equal(SteamGameState.Unknown, Read());
    }

    [Fact]
    public void AnythingThatCannotBeReadInFullIsNeverANo()
    {
        Assert.Equal(SteamGameState.Unknown, Read()); // no Steam files
        Licences(Me, new L(8));
        Assert.Equal(SteamGameState.Unknown, Read()); // no package list
        Packages();
        Assert.Equal(SteamGameState.Unknown, Read()); // a licence whose package is not in the list
        Packages(106321193, (8, [99]));
        Assert.Equal(SteamGameState.Unknown, Read()); // a format of tomorrow
        Put(@"appcache\packageinfo.vdf", [40, 85, 86, 6, 1, 0, 0, 0, 8, 0, 0, 0]);
        Assert.Equal(SteamGameState.Unknown, Read()); // cut off
        Packages(packages: (8, [99]));
        var cache = Path.Combine(Root, "userdata", $"{Me}", "config", "licensecache");
        var bytes = File.ReadAllBytes(cache);
        bytes[3] ^= 1;
        File.WriteAllBytes(cache, bytes);
        Assert.Equal(SteamGameState.Unknown, Read()); // damaged
        Assert.Equal(SteamGameState.Unknown, new SteamGameFiles().Read(null, App, Me));
        Assert.Equal(SteamGameState.Unknown, new SteamGameFiles().Read(Root, null, Me));
    }

    [Fact]
    public void AFileSteamHoldsIsCannotTellAndOneTooLargeIsNotRead()
    {
        Packages(packages: (Game, [4711]));
        Licences(Me, new L(Game));
        var list = Path.Combine(Root, "steamapps", "libraryfolders.vdf");
        Put(@"steamapps\libraryfolders.vdf", Encoding.UTF8.GetBytes("\"libraryfolders\" { }"));
        using (new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(SteamGameState.Unknown, Read());
            Assert.Null(GameFinder.Find(new Settings(App, "game.exe"), null, [], Root)); // and the search for the game goes on without it
        }
        Assert.Equal(SteamGameState.Owned, Read());
        using (var huge = new FileStream(Path.Combine(Root, "appcache", "packageinfo.vdf"), FileMode.Open)) huge.SetLength((64 << 20) + 1);
        Assert.Equal(SteamGameState.Unknown, Read());
    }

    [Fact]
    public void TheLicenceFilesAreReadAgainOnlyWhenTheirTimeOrSizeChanged()
    {
        Packages(packages: (Game, [4711]));
        Licences(Me, new L(Game));
        var files = new SteamGameFiles();
        var cache = Path.Combine(Root, "userdata", $"{Me}", "config", "licensecache");
        var written = File.GetLastWriteTimeUtc(cache);
        Assert.Equal(SteamGameState.Owned, files.Read(Root, App, Me));

        var bytes = File.ReadAllBytes(cache);
        bytes[3] ^= 1;
        File.WriteAllBytes(cache, bytes);
        File.SetLastWriteTimeUtc(cache, written);
        Assert.Equal(SteamGameState.Owned, files.Read(Root, App, Me)); // same time and size: not read
        File.SetLastWriteTimeUtc(cache, written.AddSeconds(1));
        Assert.Equal(SteamGameState.Unknown, files.Read(Root, App, Me));
    }

    // bytes made by a second, independent implementation of the scrambling: account 12345, licences of packages 0 and 7
    [Fact]
    public void ReadsAListScrambledElsewhere()
    {
        Put($@"userdata\{Me}\config\licensecache", Convert.FromBase64String("XE52QCZPHcUqSt1XMn8xf1DEWBDbWGBiVsg="));
        Packages(packages: (Game, [4711]));
        Assert.Equal(SteamGameState.Owned, Read());
    }
}
