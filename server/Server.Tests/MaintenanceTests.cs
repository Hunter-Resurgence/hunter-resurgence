using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A planned downtime (docs/server.md#planned-downtime): `admin maintenance`, the in-game toasts of the heartbeat and `GET /maintenance`.</summary>
public class MaintenanceTests : IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    static readonly long At = new DateTimeOffset(2031, 3, 10, 11, 5, 0, TimeSpan.Zero).ToUnixTimeSeconds();  // 11:05 UTC

    readonly string tmp = Directory.CreateTempSubdirectory("maintenance").FullName;
    State state = null!;
    Loopback server = null!;
    long now;

    public async ValueTask InitializeAsync()
    {
        state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.Clock = () => now;
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        DeleteDir(tmp);
    }

    (int Code, string Out, string Err) Admin(params string[] args)
    {
        StringWriter output = new(), error = new();
        var code = Maintenance.Run(args, () => state.Store, now, output, error);
        return (code, output.ToString().Trim(), error.ToString().Trim());
    }

    /// <summary>The texts of the toasts in the account's next heartbeat.</summary>
    string[] Toasts(long account = ME) =>
        [.. JsonNode.Parse(state.HeartbeatReply(account, "{\"events\": []}"u8.ToArray()))!["updates"]!.AsArray().Where(u => (long)u!["update"]! == 3 && ((string)u["text"]!).Contains("maintenance", StringComparison.OrdinalIgnoreCase)).Select(u => (string)u!["text"]!)];

    [Fact]
    public void AnnouncedTwelveMinutesAheadAHuntingPlayerGetsOneToastAtOnceThenThe10And5And1MinuteOnesNeverTwice()
    {
        now = At - 12 * 60;
        Assert.Equal(0, Admin("--at", "2031-03-10T11:05:00Z", "--minutes", "20", "--note", "New release").Code);
        Assert.Equal(["Server maintenance in 12 min\nFinish your hunt: it will be cut at 11:05 UTC"], Toasts());
        Assert.Empty(Toasts());  // the same notice again at the next heartbeat: not sent
        now = At - 10 * 60 + 10;
        Assert.Equal(["Server maintenance in 10 min\nFinish your hunt: it will be cut at 11:05 UTC"], Toasts());
        Assert.Empty(Toasts());
        now = At - 5 * 60 + 5;
        Assert.Equal(["Server maintenance in 5 min\nFinish your hunt: it will be cut at 11:05 UTC"], Toasts());
        now = At - 4 * 60;
        Assert.Empty(Toasts());
        now = At - 50;
        Assert.Equal(["Server maintenance in 1 min\nFinish your hunt: it will be cut at 11:05 UTC"], Toasts());
        Assert.Empty(Toasts());
        now = At;  // the time has come: nothing more
        Assert.Empty(Toasts());
    }

    [Fact]
    public void APlayerWhoConnectsThreeMinutesBeforeGetsOneToastAtOnceThenTheOneMinuteOne()
    {
        now = At - 3 * 60;
        Admin("--at", "11:05");
        Assert.Equal(["Server maintenance in 3 min\nFinish your hunt: it will be cut at 11:05 UTC"], Toasts());
        Assert.Empty(Toasts());
        now = At - 30;
        Assert.Equal(["Server maintenance in 1 min\nFinish your hunt: it will be cut at 11:05 UTC"], Toasts());
    }

    [Fact]
    public void EveryPlayerHasHisOwnNoticesAndNothingIsSentMoreThan30MinutesAhead()
    {
        state.CreateAccount(8, "second");
        now = At - 31 * 60;
        Admin("--at", "2031-03-10T11:05:00Z");
        Assert.Empty(Toasts());
        now = At - 29 * 60;
        Assert.Single(Toasts());
        Assert.Empty(Toasts());
        Assert.Single(Toasts(8));  // the second player was not told yet
    }

    [Fact]
    public void CancelStopsTheNoticesAndAnotherTimeStartsThemAgain()
    {
        now = At - 20 * 60;
        Admin("--at", "11:05");
        Assert.Single(Toasts());
        Assert.Equal((0, "maintenance cancelled: no more notices", ""), Admin("--cancel"));
        now = At - 5 * 60;
        Assert.Empty(Toasts());
        Assert.Equal((0, "no maintenance was announced", ""), Admin("--cancel"));
        Admin("--at", "2031-03-10T11:10:00Z");  // a new time is a new downtime: its notices come again
        Assert.Single(Toasts());
    }

    [Fact]
    public void ATimeInThePastOrABadValueIsRefusedAndNothingChanges()
    {
        now = At - 60;
        Assert.Equal((0, "announced: 2031-03-10 11:05:00 UTC (in 1 min)", ""), Admin("--at", "11:05"));
        string[][] refused = [["--at", "2031-03-10T11:04:00Z"], ["--at", "10:00"], ["--at", "soon"], ["--at", "11:30", "--minutes", "0"], ["--at", "11:30", "--minutes", "x"],
            ["--at", "11:30", "--note", new string('x', Maintenance.MaxNote + 1)], ["--cancel", "--at", "11:30"], ["--note", "alone"], ["--at"], ["now"]];
        foreach (var bad in refused)
            Assert.Equal(1, Admin(bad).Code);
        Assert.Equal("2031-03-10 11:05:00 UTC (in 1 min)", Admin().Out);  // still the first one
        Assert.StartsWith("--at 2031-03-10 10:00:00 UTC is in the past", Admin("--at", "10:00").Err);
    }

    [Fact]
    public void TheToastFollowsTheLaunchLanguageAndIsEnglishForAnyOther()
    {
        now = At - 5 * 60;
        Admin("--at", "11:05");
        state.NoteLanguage(ME, "fr_FR");
        Assert.Equal(["Maintenance du serveur dans 5 min\nTerminez votre chasse : elle sera coupée à 11:05 UTC"], Toasts());
        state.CreateAccount(8, "second");
        state.NoteLanguage(8, "ka_KA");  // a language with no text
        Assert.Equal(["Server maintenance in 5 min\nFinish your hunt: it will be cut at 11:05 UTC"], Toasts(8));
    }

    // #1395, #2153: the Turkish notice is worded without the letters the toast font lacks; Romanian comma-below letters are mapped to the cedilla ones it draws
    [Fact]
    public void TheTurkishToastIsDrawnAndRomanianCommaBelowLettersAreDrawnAsCedillaOnes()
    {
        now = At - 5 * 60;
        Admin("--at", "11:05");
        // neither wording holds "maintenance", which `Toasts` looks for: every update 3
        IEnumerable<string> All(long account) => JsonNode.Parse(state.HeartbeatReply(account, "{\"events\": []}"u8.ToArray()))!["updates"]!.AsArray().Where(u => (long)u!["update"]! == 3).Select(u => (string)u!["text"]!);
        state.NoteLanguage(ME, "tr_TR");
        Assert.Equal(["Sunucu 5 dk sonra ge\u00E7ici olarak kapanacak\nAv 11:05 UTC'de kesilecek: daha \u00F6nce bitirin"], All(ME));
        state.CreateAccount(8, "second");
        state.NoteLanguage(8, "ro_RO");
        Assert.Equal(["Mentenan\u0163\u0103 server \u00EEn 5 min\nTermina\u0163i v\u00E2n\u0103toarea: va fi \u00EEntrerupt\u0103 la 11:05 UTC"], All(8));
    }

    [Fact]
    public void EveryLauncherLanguageHasItsOwnToastWithTheMinutesAndTheTime()
    {
        var english = Maintenance.ToastText(null, At, At - 600);
        foreach (var language in MissionTexts.Languages)
        {
            var text = Maintenance.ToastText(language, At, At - 600);
            Assert.NotEqual(english, text);
            Assert.True(text.Contains("10") && text.Contains("11:05") && text.Count(c => c == '\n') == 1, language);
        }
    }

    [Fact]
    public async Task TheBannerReadIsPublicAndEmptyWhenNothingIsAnnouncedOrTheTimeHasPassed()
    {
        async Task<(JsonNode Body, string? Cache)> Get()
        {
            var reply = await server.SendAsync("GET", "web.test", "/maintenance");
            Assert.Equal(200, reply.Status);
            return (JsonNode.Parse(reply.Body)!, reply.Headers.FirstOrDefault(h => h.Name == "Cache-Control").Value);
        }
        now = At - 3600;
        Assert.Equal("{}", (await Get()).Body.ToJsonString());
        Admin("--at", "11:05", "--minutes", "20", "--note", "New release");
        Assert.Equal("{}", (await Get()).Body.ToJsonString());  // read once in 30 s: the new row shows after that
        now += State.OnlineCacheSeconds;
        var (body, cache) = await Get();
        Assert.Equal(($"{{\"at\":{At},\"minutes\":20,\"note\":\"New release\"}}", "public, max-age=30"), (body.ToJsonString(), cache));
        Admin("--at", "11:05");  // no length and no note: they are null
        Assert.Equal(20, (int)(await Get()).Body["minutes"]!);  // still the cached row
        now += State.OnlineCacheSeconds;
        Assert.Equal($"{{\"at\":{At},\"minutes\":null,\"note\":null}}", (await Get()).Body.ToJsonString());
        now = At;  // the cached row's time has come: gone at once
        Assert.Equal("{}", (await Get()).Body.ToJsonString());
    }
}
