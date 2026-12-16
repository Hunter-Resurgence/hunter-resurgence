using System.Text.Json.Nodes;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The `photo_store` block of settings.json: what is refused (always by its key, never with a value), the store it selects and that its secret reaches no output.</summary>
[Collection("ProcessState")]  // a test swaps the console
public class PhotoStoreSettingsTests : IDisposable
{
    const string Secret = "hunter2-secret-9z";
    readonly string tmp = Directory.CreateTempSubdirectory("photo-settings").FullName;

    public void Dispose() => DeleteDir(tmp);

    static JsonObject Block() => new()
    {
        ["endpoint"] = "https://acct.eu.r2.test", ["bucket"] = "my-bucket.v1", ["access_key_id"] = "AKIAFAKEKEY", ["secret_access_key"] = Secret,
    };

    JsonObject Minimal(JsonNode? block = null)
    {
        var o = new JsonObject();
        foreach (var k in Replay.HostKeys) o[k] = k[..^"_host".Length] + ".test";
        o["install_dir"] = "game-copy";
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80 });
        if (block is not null) o["photo_store"] = block;
        return o;
    }

    Settings Load(JsonObject o)
    {
        var file = Path.Combine(tmp, "settings.json");
        File.WriteAllText(file, o.ToJsonString());
        return Settings.Load(file);
    }

    /// <summary>Every way the block can be wrong, as (the key it must be refused by, the block).</summary>
    static IEnumerable<(string Key, JsonNode Block)> Wrong()
    {
        foreach (var key in new[] { "endpoint", "bucket", "access_key_id", "secret_access_key" })
        {
            var missing = Block();
            missing.Remove(key);
            yield return (key, missing);
            foreach (JsonNode? value in new JsonNode?[] { "", 5, true, new JsonArray() })
            {
                var wrong = Block();
                wrong[key] = value;
                yield return (key, wrong);
            }
        }
        var unknown = Block();
        unknown["extra"] = "x";
        yield return ("extra", unknown);
        foreach (var endpoint in new[] { "http://acct.eu.r2.test", "https://user:hunter2-pw@acct.eu.r2.test", "https://acct.eu.r2.test/path", "https://acct.eu.r2.test/bkt/", "https://acct.eu.r2.test/?x=1",
                     "https://acct.eu.r2.test?x=1", "https://acct.eu.r2.test/#frag", "acct.eu.r2.test", "ftp://acct.eu.r2.test", "https://"})
        {
            var wrong = Block();
            wrong["endpoint"] = endpoint;
            yield return ("endpoint", wrong);
        }
        foreach (var bucket in new[] { "ab", new string('a', 64), "UPPER", "a_b", "a b", "a/b", "bücket" })
        {
            var wrong = Block();
            wrong["bucket"] = bucket;
            yield return ("bucket", wrong);
        }
    }

    [Fact]
    public void EveryWrongBlockIsRefusedByItsKeyAndNeverQuotesAValue()
    {
        foreach (var (key, block) in Wrong())
        {
            var message = Assert.Throws<InvalidDataException>(() => Load(Minimal(block))).Message;
            Assert.StartsWith($"photo_store.{key}:", message);
            Assert.DoesNotContain("hunter2", message);
            Assert.DoesNotContain("AKIAFAKEKEY", message);
            Assert.DoesNotContain("acct.eu", message);
        }
        foreach (JsonNode notAnObject in new JsonNode[] { "text", 5, new JsonArray() })
            Assert.StartsWith("photo_store:", Assert.Throws<InvalidDataException>(() => Load(Minimal(notAnObject))).Message);
    }

    [Fact]
    public void ABlockWithAnHttpsHostIsAcceptedWithOrWithoutATrailingSlash()
    {
        foreach (var endpoint in new[] { "https://acct.eu.r2.test", "https://acct.eu.r2.test/", "https://127.0.0.1:9000" })
        {
            var block = Block();
            block["endpoint"] = endpoint;
            var config = R2Config.Parse(Load(Minimal(block)).Cfg["photo_store"])!;
            Assert.Equal(new Uri(endpoint).Authority, config.Endpoint.Authority);
            Assert.Equal(("my-bucket.v1", "AKIAFAKEKEY", Secret), (config.Bucket, config.AccessKeyId, config.SecretAccessKey));
        }
    }

    [Fact]
    public void NoBlockANullOrAnEmptyBlockIsTheDiskStore()
    {
        var withNull = Minimal();
        withNull["photo_store"] = null;
        var withEmpty = Minimal();
        withEmpty["photo_store"] = "";  // an empty text is unset
        foreach (var o in new[] { Minimal(), withNull, withEmpty })
        {
            var settings = Load(o);
            Assert.Null(settings.Cfg["photo_store"]);
            var store = PhotoStores.Open(settings.Cfg, settings.DataDir);
            Assert.IsType<DiskPhotoStore>(store);
            Assert.True(store.Write(7, "a.jpg", [1]));
            Assert.True(File.Exists(Path.Combine(settings.DataDir, "photos", "7", "a.jpg")));
        }
    }

    [Fact]
    public void ABlockIsTheBucketWithTheFolderBehindItAndOnlyForTheSettingsOwnDataFolder()
    {
        var settings = Load(Minimal(Block()));
        Assert.IsType<FallbackPhotoStore>(Assert.IsType<KnownNamesPhotoStore>(PhotoStores.Open(settings.Cfg, settings.DataDir)).Inner);
        Assert.IsType<FallbackPhotoStore>(Assert.IsType<KnownNamesPhotoStore>(PhotoStores.Open(settings.Cfg, settings.DataDir + Path.DirectorySeparatorChar)).Inner);
        // a command that works on a scratch copy of the database (boards-check, campaign-check) never reaches the real pictures
        Assert.IsType<DiskPhotoStore>(PhotoStores.Open(settings.Cfg, Path.Combine(tmp, "scratch")));
    }

    [Fact]
    public void TheStartLineNamesTheStoreInForceAndNeverTheKeys()
    {
        var disk = Load(Minimal());
        Assert.Equal($"photo store: disk {Path.Combine(disk.DataDir, "photos")}", PhotoStores.StartLine(disk.Cfg, disk.DataDir));
        var bucket = Load(Minimal(Block()));
        var line = PhotoStores.StartLine(bucket.Cfg, bucket.DataDir);
        Assert.Equal($"photo store: R2 bucket my-bucket.v1 at acct.eu.r2.test, local folder {Path.Combine(bucket.DataDir, "photos")} as the fallback", line);
        Assert.DoesNotContain(Secret, line);
    }

    [Fact]
    public void TheStateOfEveryCommandGetsTheSettingsStore()
    {
        using var host = new ProgramHost();
        Assert.IsType<DiskPhotoStore>(host.Open().Photos);
        host.Config["photo_store"] = Block();
        Assert.IsType<FallbackPhotoStore>(Assert.IsType<KnownNamesPhotoStore>(host.Open().Photos).Inner);
    }

    [Fact]
    public async Task TheSecretIsInNoLogLineExceptionCfgDumpOrOpenApiDocument()
    {
        Settings settings = null!;
        var seen = new List<string> { ConsoleText(() => settings = Load(Minimal(Block())), mayBeEmpty: true) };
        seen.Add(settings.Cfg.ToJsonString());
        seen.Add(settings.Cfg["photo_store"]!.ToJsonString());
        seen.Add(settings.Cfg["photo_store"]!.ToString());
        seen.Add(R2Config.Parse(settings.Cfg["photo_store"])!.ToString());
        seen.Add(PhotoStores.StartLine(settings.Cfg, settings.DataDir));
        foreach (var (_, block) in Wrong())
        {
            block["secret_access_key"] ??= Secret;  // the secret is in the file whatever else is wrong
            try { Load(Minimal(block)); }
            catch (InvalidDataException e) { seen.Add(e.ToString()); }
        }
        var state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        await using (var server = await Loopback.StartAsync(new Replay.Game(settings.Cfg, state, tmp), tmp))
        {
            seen.Add(await server.Http.GetStringAsync("http://localhost/openapi/game.json"));
            seen.Add(await server.Http.GetStringAsync("http://localhost/openapi/admin.json"));
        }
        Assert.True(seen.Count >= 45);  // six dumps and lines, the refusal of each of the 37 blocks that stay wrong with the secret put in, two documents
        Assert.All(seen, text => Assert.DoesNotContain(Secret, text));
    }
}
