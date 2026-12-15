using System.Text.Json.Nodes;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The `backup_store` block of settings.json: what is refused (always by its key, never with a value), `keep_local`, and that its secret reaches no dump of the cfg.</summary>
[Collection("ProcessState")]  // a test swaps the console
public class BackupStoreConfigTests : IDisposable
{
    const string Secret = "hunter2-backup-secret-9z";
    readonly string tmp = Directory.CreateTempSubdirectory("backup-settings").FullName;

    public void Dispose() => DeleteDir(tmp);

    static JsonObject Block() => new()
    {
        ["endpoint"] = "https://acct.eu.r2.test", ["bucket"] = "my-backups.v1", ["access_key_id"] = "AKIABACKUPKEY", ["secret_access_key"] = Secret,
    };

    Settings Load(JsonNode? block)
    {
        var o = new JsonObject();
        foreach (var k in Replay.HostKeys) o[k] = k[..^"_host".Length] + ".test";
        o["install_dir"] = "game-copy";
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80 });
        if (block is not null) o["backup_store"] = block;
        var file = Path.Combine(tmp, "settings.json");
        File.WriteAllText(file, o.ToJsonString());
        return Settings.Load(file);
    }

    [Fact]
    public void TheHappyBlockHasTheFourKeysAndKeepsTwoLocalByDefault()
    {
        var config = BackupStoreConfig.Parse(Block())!;
        Assert.Equal(("acct.eu.r2.test", "my-backups.v1", "AKIABACKUPKEY", Secret), (config.Store.Endpoint.Host, config.Store.Bucket, config.Store.AccessKeyId, config.Store.SecretAccessKey));
        Assert.Equal(2, config.KeepLocal);
        Assert.Equal("acct.eu.r2.test/my-backups.v1", config.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(30)]
    public void KeepLocalIsAWholeNumberFrom1To30(int keep)
    {
        var block = Block();
        block["keep_local"] = keep;
        Assert.Equal(keep, BackupStoreConfig.Parse(block)!.KeepLocal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("31")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"2\"")]
    [InlineData("true")]
    [InlineData("[]")]
    [InlineData("null")]
    public void AnotherKeepLocalIsRefusedByItsKey(string value)
    {
        var block = Block();
        block["keep_local"] = JsonNode.Parse(value);
        var message = Assert.Throws<InvalidDataException>(() => BackupStoreConfig.Parse(block)).Message;
        Assert.StartsWith("backup_store.keep_local:", message);
        Assert.DoesNotContain(Secret, message);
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
        foreach (var endpoint in new[] { "http://acct.eu.r2.test", "https://user:hunter2-pw@acct.eu.r2.test", "https://acct.eu.r2.test/path", "https://acct.eu.r2.test/?x=1", "acct.eu.r2.test", "https://" })
        {
            var wrong = Block();
            wrong["endpoint"] = endpoint;
            yield return ("endpoint", wrong);
        }
        foreach (var bucket in new[] { "ab", new string('a', 64), "UPPER", "a_b", "a b", "a/b" })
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
            var message = Assert.Throws<InvalidDataException>(() => Load(block)).Message;
            Assert.StartsWith($"backup_store.{key}:", message);
            Assert.DoesNotContain("hunter2", message);
            Assert.DoesNotContain("AKIABACKUPKEY", message);
            Assert.DoesNotContain("acct.eu", message);
        }
        foreach (JsonNode notAnObject in new JsonNode[] { "text", 5, new JsonArray() })
            Assert.StartsWith("backup_store:", Assert.Throws<InvalidDataException>(() => Load(notAnObject)).Message);
    }

    [Fact]
    public void AbsentNullOrAnEmptyTextIsNoBlock()
    {
        Assert.Null(BackupStoreConfig.Parse(null));
        Assert.Null(BackupStoreConfig.Parse(""));
        Assert.Null(Load(null).Cfg["backup_store"]);
        Assert.Null(Load("").Cfg["backup_store"]);
    }

    [Fact]
    public void TheBlocksAreIndependentAndThePhotoStoreStillSaysPhotoStore()
    {
        var settings = Load(new JsonObject { ["endpoint"] = "https://acct.eu.r2.test", ["bucket"] = "my-backups.v1", ["access_key_id"] = "k", ["secret_access_key"] = "s", ["keep_local"] = 5 });
        Assert.Null(settings.Cfg["photo_store"]);
        Assert.Equal(5, BackupStoreConfig.Parse(settings.Cfg["backup_store"])!.KeepLocal);
        Assert.StartsWith("photo_store.keep_local:", Assert.Throws<InvalidDataException>(() => R2Config.Parse(new JsonObject { ["keep_local"] = 5 })).Message);
    }

    [Fact]
    public void TheSecretIsInNoCfgDumpToStringOrErrorText()
    {
        Settings settings = null!;
        var seen = new List<string> { ConsoleText(() => settings = Load(Block()), mayBeEmpty: true) };
        seen.Add(settings.Cfg.ToJsonString());
        seen.Add(settings.Cfg["backup_store"]!.ToJsonString());
        seen.Add(settings.Cfg["backup_store"]!.ToString());
        seen.Add(BackupStoreConfig.Parse(settings.Cfg["backup_store"])!.ToString());
        seen.Add(BackupStoreConfig.Parse(settings.Cfg["backup_store"])!.Store.ToString());
        foreach (var (_, block) in Wrong())
        {
            block["secret_access_key"] ??= Secret;  // the secret is in the file whatever else is wrong
            try { Load(block); }
            catch (InvalidDataException e) { seen.Add(e.ToString()); }
        }
        Assert.NotEmpty(seen);
        foreach (var text in seen)
        {
            Assert.DoesNotContain(Secret, text);
            Assert.DoesNotContain("AKIABACKUPKEY", text);
        }
        Assert.Contains("acct.eu.r2.test/my-backups.v1", settings.Cfg["backup_store"]!.ToJsonString());
    }
}
