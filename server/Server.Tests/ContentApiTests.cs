using System.Net;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The content packages (docs/server.md#content-packages): the operator's files as they lie in <c>content/</c>, and nothing else of the data folder.</summary>
[Trait("Category", "Integration")]
public class ContentApiTests : IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    readonly string tmp = Directory.CreateTempSubdirectory("contentapi").FullName;
    string Folder => Path.Combine(tmp, "content");
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        var state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        DeleteDir(tmp);
    }

    Task<HttpResponseMessage> Get(string path, string host = "web.test") => server.Http.GetAsync($"http://{host}{path}");

    [Fact]
    public async Task TheListItsSignatureAndTheFilesAreServedAsTheyLieAndNothingElseIs()
    {
        Directory.CreateDirectory(Folder);
        byte[] list = [1, 2, 3], signature = [4, 5], archive = [6, 7, 8, 9];
        File.WriteAllBytes(Path.Combine(Folder, ContentApi.ListFile), list);
        File.WriteAllBytes(Path.Combine(Folder, ContentApi.SignatureFile), signature);
        File.WriteAllBytes(Path.Combine(Folder, "pack_v1.arc"), archive);
        File.WriteAllText(Path.Combine(tmp, "secret.arc"), "outside the folder");

        using var l = await Get("/content/list");
        Assert.Equal(list, await l.Content.ReadAsByteArrayAsync());
        Assert.Equal("no-cache", l.Headers.CacheControl?.ToString());
        Assert.Equal(signature, await (await Get("/content/list.sig")).Content.ReadAsByteArrayAsync());
        Assert.Equal(archive, await (await Get("/content/files/pack_v1.arc")).Content.ReadAsByteArrayAsync());

        foreach (var path in new[] { "/content/files/list.json", "/content/files/list.sig", "/content/files/missing.arc", "/content/files/..%2Fsecret.arc", "/content/files/pack_v1.exe", "/content/files/pack_v1.arc%0A", "/content/files/pack_v1.ARC" })
            Assert.Equal(HttpStatusCode.NotFound, (await Get(path)).StatusCode);
    }

    [Fact]
    public async Task ABlockListIsServedWithRangesAndNoNameReachesAnotherFolder()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "sub"));
        File.WriteAllBytes(Path.Combine(Folder, "pack_v1.blocks"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(Folder, "sub", "pack_v1.blocks"), "below the folder");
        File.WriteAllText(Path.Combine(tmp, "secret.blocks"), "outside the folder");

        using var whole = await Get("/content/files/pack_v1.blocks");
        Assert.Equal([1, 2, 3, 4], await whole.Content.ReadAsByteArrayAsync());
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://web.test/content/files/pack_v1.blocks") { Headers = { Range = new(1, 2) } };
        using var part = await server.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal("bytes 1-2/4", part.Content.Headers.ContentRange?.ToString());
        Assert.Equal([2, 3], await part.Content.ReadAsByteArrayAsync());

        foreach (var name in new[] { "..%2Fsecret.blocks", "..%5Csecret.blocks", "sub%2Fpack_v1.blocks", "sub%5Cpack_v1.blocks", "sub/pack_v1.blocks", "pack_v1.tab.blocks", ".blocks", "pack_v1.BLOCKS" })
            Assert.Equal(HttpStatusCode.NotFound, (await Get($"/content/files/{name}")).StatusCode);
    }

    [Fact]
    public async Task WithoutAListTheAnswerIs404AndOnlyTheWebsitesHostAnswers()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Get("/content/list")).StatusCode);
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(Path.Combine(Folder, ContentApi.ListFile), [1]);
        Assert.Equal(HttpStatusCode.OK, (await Get("/content/list")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await Get("/content/list", "other.test")).StatusCode);
    }
}
