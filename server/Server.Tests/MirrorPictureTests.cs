using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;

namespace Resurgence.Server.Tests;

/// <summary>A mirror file with a picture's name that is no such picture (the original site answered an HTML page for a picture it had dropped): the start warns, a request is a miss (#1498).</summary>
public class MirrorPictureTests : IDisposable
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["install_dir"] = "no-install" };  // no such folder: an install with no archives

    static readonly byte[] Html = Encoding.ASCII.GetBytes("<!DOCTYPE html><html><body>not found</body></html>"),
        Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1], Png = [0x89, 0x50, 0x4E, 0x47, 2], Gif = [.. "GIF89a"u8], Webp = [.. "RIFF\u0004\0\0\0WEBPVP8 "u8];

    readonly string tmp = Directory.CreateTempSubdirectory("mirror-pictures").FullName;

    public void Dispose() => Directory.Delete(tmp, true);

    void Put(string path, byte[] body)
    {
        var f = Path.Combine(tmp, "static.test", path);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllBytes(f, body);
    }

    /// <summary>A server started on the mirror as it is now, and what the start's check of it wrote.</summary>
    (Game Game, string Log) Start()
    {
        Game game = null!;
        var log = Fixtures.ConsoleText(() => (game = new Game(Cfg, null, tmp)).MirrorChecked.Wait(), mayBeEmpty: true);
        return (game, log);
    }

    static Reply Get(Game game, string path) => game.Fallback(new("GET", "static.test", path, "", _ => null, [], false));

    static void Served(Game game, string path, byte[] body, string type)
    {
        var reply = Get(game, path);
        Assert.Equal("mirror", reply.Source);
        Assert.Equal(body, reply.Body);
        Assert.Contains(("Content-Type", type), reply.Headers);
    }

    static void Missed(Game game, string path)
    {
        var reply = Get(game, path);
        Assert.Equal((404, "miss"), (reply.Status, reply.Source));
        Assert.Empty(reply.Body);
        Assert.Contains(("Cache-Control", "no-store"), reply.Headers);
    }

    [Theory]
    [InlineData("img/doc_64.jpg")]
    [InlineData("img/doc.jpeg")]
    [InlineData("img/paw.png")]
    [InlineData("img/paw.gif")]
    [InlineData("img/paw.webp")]
    [InlineData("img/DOC.JPG")]
    public void APageUnderAPicturesNameIsWarnedOfAndMissed(string path)
    {
        Put(path, Html);
        var (game, log) = Start();
        Assert.Contains("mirror: WARNING 1 picture file(s)", log);
        Assert.Contains($"static.test/{path}", log);
        Missed(game, "/" + path);
    }

    [Fact]
    public void RealPicturesAreServedAndNothingIsWarned()
    {
        (string Path, byte[] Body, string Type)[] pictures =
            [("a.jpg", Jpeg, "image/jpeg"), ("b.JPEG", Jpeg, "image/jpeg"), ("c.PNG", Png, "image/png"), ("d.gif", Gif, "image/gif"), ("e.webp", Webp, "image/webp")];
        foreach (var p in pictures) Put(p.Path, p.Body);
        var (game, log) = Start();
        Assert.DoesNotContain("mirror:", log);
        foreach (var p in pictures) Served(game, "/" + p.Path, p.Body, p.Type);
    }

    [Theory]
    [InlineData("img/empty.png", new byte[0])]
    [InlineData("img/short.jpg", new byte[] { 0xFF, 0xD8 })]
    [InlineData("img/png.jpg", new byte[] { 0x89, 0x50, 0x4E, 0x47 })]  // another type's bytes: not what the name says
    public void AnEmptyCutOffOrMisnamedPictureIsWarnedOfAndMissed(string path, byte[] body)
    {
        Put(path, body);
        var (game, log) = Start();
        Assert.Contains($"static.test/{path}", log);
        Missed(game, "/" + path);
    }

    [Fact]
    public void TheWarningIsOneLineWithTheFullCountAndTenPaths()
    {
        for (var i = 0; i < 13; i++) Put($"img/{i:00}.jpg", Html);
        Put("img/good.jpg", Jpeg);
        var line = Assert.Single(Start().Log.Split('\n'), l => l.StartsWith("mirror:", StringComparison.Ordinal));
        Assert.Contains("WARNING 13 picture file(s)", line);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"static.test/img/{i:00}.jpg"), line.TrimEnd('\r')[(line.IndexOf("): ", StringComparison.Ordinal) + 3)..].Split(", ")[..^1]);
        Assert.DoesNotContain("10.jpg", line);
    }

    [Fact]
    public void AFileThatIsNotAPictureByNameIsNotChecked()
    {
        Put("page.html", Html);
        Put("icon.svg", Html);
        var (game, log) = Start();
        Assert.DoesNotContain("mirror:", log);
        Served(game, "/page.html", Html, "text/html");
        Served(game, "/icon.svg", Html, "image/svg+xml");
    }

    [Fact]
    public void AFileTheOperatorReplacesCountsWithoutARestart()
    {
        Put("img/paw.png", Html);
        Put("img/doc.jpg", Jpeg);
        var (game, _) = Start();
        Put("img/paw.png", Png);
        Put("img/doc.jpg", Html);
        Served(game, "/img/paw.png", Png, "image/png");
        Missed(game, "/img/doc.jpg");
    }
}
