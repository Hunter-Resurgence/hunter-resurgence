using System.Net;
using System.Text.Json.Nodes;

namespace Resurgence.Server.Tests;

/// <summary>The check-ins of the daily jobs (#2398): the address, the retries, what `backup --offsite` reports, and the `check-in` command. The script's own monitors are docs/deploy.md's.</summary>
[Collection("ProcessState")]  // Alerts.Shared, CheckIn.Pause and the entry point's console and exit hook are process-wide
public class CheckInTests : IDisposable
{
    const string Key = "publickey1", Dsn = $"https://{Key}@errors.test/42";

    readonly string tmp = Directory.CreateTempSubdirectory("check-in").FullName;
    readonly string data, bak;
    readonly MemoryBackupStore bucket = new();
    readonly Service service = new();
    readonly StringWriter output = new(), error = new();
    readonly JsonObject cfg = new()
    {
        ["sentry_dsn"] = Dsn,
        ["backup_store"] = new JsonObject { ["endpoint"] = $"https://{FakeR2.Host}", ["bucket"] = FakeR2.Bucket, ["access_key_id"] = FakeR2.AccessKey, ["secret_access_key"] = FakeR2.Secret },
    };
    readonly TimeSpan pause = CheckIn.Pause;

    public CheckInTests()
    {
        CheckIn.Pause = TimeSpan.Zero;
        (data, bak) = (Path.Combine(tmp, "data"), Path.Combine(tmp, "bak"));
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(bak);
        new Store(Path.Combine(data, "state.db")).CreateAccount(1, "one", new JsonObject { ["user_id"] = 1, ["handle"] = "one" });
    }

    public void Dispose()
    {
        CheckIn.Pause = pause;
        Fixtures.DeleteDir(tmp);
    }

    /// <summary>The error tracking service: every address asked for, and what it was as `monitor status`. `Answer` gets the number of the try, from 1.</summary>
    sealed class Service : HttpMessageHandler
    {
        public readonly List<string> Addresses = [], Sent = [];
        public Func<int, HttpStatusCode> Answer = _ => HttpStatusCode.Accepted;
        public Action<string>? OnCheckIn;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            Addresses.Add(uri.AbsoluteUri);
            var what = $"{uri.Segments[^2].TrimEnd('/')} {uri.Query.Split('&')[0]["?status=".Length..]}";
            Sent.Add(what);
            OnCheckIn?.Invoke(what);
            return Task.FromResult(new HttpResponseMessage(Answer(Addresses.Count)));
        }
    }

    static string Today => DateTime.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    int Backup(params string[] args) => DbBackup.Command(args, data, cfg, output, error, _ => bucket, new HttpClient(service));

    int Send(params string[] args) => CheckIn.Command(args, cfg, output, error, new HttpClient(service));

    [Fact]
    public void ARunReportsItsCopyBeforeTheUploadAndTheUploadBeforeThePruning()
    {
        var old = Path.Combine(bak, "state-20200101.db");
        File.WriteAllText(old, "old");
        File.WriteAllText(Path.Combine(bak, "state-20200102.db"), "older");
        List<string> order = [];
        service.OnCheckIn = what => order.Add($"{what}, old copy {(File.Exists(old) ? "there" : "gone")}");
        bucket.Fault = (method, _) => { if (method == "Put") order.Add("put"); return null; };

        Assert.Equal(0, Backup(bak, "--offsite"));

        Assert.Equal(["backup ok, old copy there", "put", "put", "put", "backup-offsite ok, old copy there"], order);
        Assert.False(File.Exists(old));
    }

    [Fact]
    public void WithoutABucketOnlyTheCopyIsReported()
    {
        cfg.Remove("backup_store");
        Assert.Equal(0, Backup(bak, "--offsite"));
        Assert.Equal(["backup ok"], service.Sent);
    }

    [Fact]
    public void WithoutOffsiteNothingIsReported()
    {
        Assert.Equal(0, Backup(bak));
        Assert.Empty(service.Sent);
    }

    [Fact]
    public void WithoutADsnNothingIsSent()
    {
        cfg.Remove("sentry_dsn");
        Assert.Equal(0, Backup(bak, "--offsite"));
        Assert.Empty(service.Addresses);
    }

    [Fact]
    public void ACopyThatThrowsIsAnErrorOfBoth()
    {
        Directory.CreateDirectory(Path.Combine(bak, $"state-{Today}.db"));  // the rename onto the day's copy fails
        Assert.ThrowsAny<Exception>(() => Backup(bak, "--offsite"));
        Assert.Equal(["backup error", "backup-offsite error"], service.Sent);
    }

    [Fact]
    public void AFailedRotationIsAnErrorAndTheCopysLineIsInTheLog()
    {
        cfg.Remove("backup_store");
        var old = Path.Combine(bak, "state-20200101.db");
        File.WriteAllText(old, "old");
        Directory.CreateDirectory(old + ".offsite");  // a note that cannot be deleted
        Assert.ThrowsAny<Exception>(() => Backup(bak, "1", "--offsite"));
        Assert.Equal(["backup error"], service.Sent);
        Assert.Contains($"backup: {Path.Combine(bak, $"state-{Today}.db")}", Lines(output));
    }

    [Fact]
    public void ACopyTheRotationTookAwayIsNotOk()
    {
        cfg.Remove("backup_store");
        File.WriteAllText(Path.Combine(bak, "state-99990101.db"), "from a clock that ran ahead");
        Assert.Equal(0, Backup(bak, "1", "--offsite"));
        Assert.False(File.Exists(Path.Combine(bak, $"state-{Today}.db")));
        Assert.Equal(["backup error"], service.Sent);
    }

    [Fact]
    public void ARunThatFindsNoDatabaseIsAnErrorOfBothAndStillExits0()
    {
        var empty = Directory.CreateDirectory(Path.Combine(tmp, "empty")).FullName;
        File.WriteAllText(Path.Combine(bak, "state-20200101.db"), "old");  // goes up all the same, which does not make the run ok
        Assert.Equal(0, DbBackup.Command([bak, "--offsite"], empty, cfg, output, error, _ => bucket, new HttpClient(service)));
        Assert.Single(bucket.Objects);
        Assert.Equal(["backup error", "backup-offsite error"], service.Sent);
    }

    [Fact]
    public void AFailedUploadIsAnErrorOfTheUploadOnly()
    {
        bucket.Fault = (method, _) => method == "Put" ? new R2Exception("R2 PutObject: HTTP 500") : null;
        Assert.Equal(2, Backup(bak, "--offsite"));
        Assert.Equal(["backup ok", "backup-offsite error"], service.Sent);
    }

    [Fact]
    public void ARunAnotherOnesLockRefusesReportsNothing()
    {
        using var held = new FileStream(Path.Combine(bak, "backup.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsAny<IOException>(() => Backup(bak, "--offsite"));
        Assert.Empty(service.Sent);
    }

    [Fact]
    public void AnyOtherLockErrorIsAnErrorOfBoth()
    {
        Directory.CreateDirectory(Path.Combine(bak, "backup.lock"));
        Assert.ThrowsAny<Exception>(() => Backup(bak, "--offsite"));
        Assert.Equal(["backup error", "backup-offsite error"], service.Sent);
    }

    [Fact]
    public void SettingsThatCannotBeReadExit3AndReportNothing()
    {
        using var host = new ProgramHost();
        host.Config["sentry_dsn"] = Dsn;
        host.Config["backup_store"] = "not a block";
        var (code, _, _) = WithService(() => host.Run(["backup", bak, "--offsite"]));
        Assert.Equal(3, code);
        Assert.Empty(service.Sent);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public void ACheckInThatFailsLeavesTheExitCodeOfTheRun(bool uploadFails, int code)
    {
        service.Answer = _ => HttpStatusCode.InternalServerError;
        if (uploadFails) bucket.Fault = (method, _) => method == "Put" ? new R2Exception("R2 PutObject: HTTP 500") : null;
        Assert.Equal(code, Backup(bak, "--offsite"));
        Assert.Equal(6, service.Sent.Count);  // 3 tries of each of the two
        Assert.True(File.Exists(Path.Combine(bak, $"state-{Today}.db")));
    }

    [Fact]
    public void ACheckInIsTriedAgainUntilTheServiceAnswers()
    {
        service.Answer = n => n < 3 ? HttpStatusCode.BadGateway : HttpStatusCode.Accepted;
        Assert.Equal(0, Send("disk", "ok"));
        Assert.Equal(["disk ok", "disk ok", "disk ok"], service.Sent);
    }

    [Theory]
    [InlineData("errors.test/42", null, "https://errors.test/api/42/cron/disk/publickey1/?status=ok&environment=production")]
    [InlineData("errors.test/sentry/a/42", "staging 2", "https://errors.test/sentry/a/api/42/cron/disk/publickey1/?status=ok&environment=staging%202")]
    [InlineData("errors.test:8443/42/", "", "https://errors.test:8443/api/42/cron/disk/publickey1/?status=ok&environment=production")]
    public void TheAddressHoldsOnlyTheMonitorTheStatusTheEnvironmentAndThePublicKey(string rest, string? environment, string address)
    {
        cfg["sentry_dsn"] = $"https://{Key}:oldsecret@{rest}";
        cfg["sentry_environment"] = environment;
        Assert.Equal(0, Send("disk", "ok"));
        Assert.Equal(address, Assert.Single(service.Addresses));
    }

    [Fact]
    public void NoOutputLineHoldsTheKeyOrTheAddress()
    {
        Assert.Equal(0, Send("disk", "ok"));
        service.Answer = _ => HttpStatusCode.NotFound;
        Assert.Equal(2, Send("disk", "error"));
        service.OnCheckIn = _ => throw new HttpRequestException($"no route to {service.Addresses[^1]}");
        Assert.Equal(2, Send("disk", "error"));

        Assert.Equal(["check-in disk ok: sent"], Lines(output));
        Assert.Equal(["check-in disk error not sent: HTTP 404", "check-in disk error not sent: HttpRequestException"], Lines(error));
    }

    [Fact]
    public void WithoutADsnTheCommandSaysSoAndExits0()
    {
        cfg.Remove("sentry_dsn");
        Assert.Equal(0, Send("disk", "ok"));
        Assert.Equal(["check-in disk: nothing sent, settings.json has no sentry_dsn"], Lines(output));
        Assert.Empty(service.Addresses);
    }

    [Theory]
    [InlineData]
    [InlineData("disk")]
    [InlineData("disk", "fine")]
    [InlineData("disk", "ok", "now")]
    [InlineData("", "ok")]
    [InlineData("Disk", "ok")]
    [InlineData("disk/..", "ok")]
    [InlineData("disk\n", "ok")]
    [InlineData("one-character-longer-than-any-monitor-name-may-be-x", "ok")]  // 51
    public void AWrongCommandLineExits1AndSendsNothing(params string[] args)
    {
        Assert.Equal(1, Send(args));
        Assert.StartsWith("usage: check-in ", Assert.Single(Lines(error)));
        Assert.Empty(service.Addresses);
    }

    [Fact]
    public void TheEntryPointSendsAndExitsByTheOutcome()
    {
        using var host = new ProgramHost();
        host.Config["sentry_dsn"] = Dsn;
        Assert.Equal(0, WithService(() => host.Run(["check-in", "missions-audit", "ok"])).Code);
        Assert.Equal(["missions-audit ok"], service.Sent);
        Assert.Equal(1, WithService(() => host.Run(["check-in", "missions-audit"])).Code);
        service.Answer = _ => HttpStatusCode.InternalServerError;
        Assert.Equal(2, WithService(() => host.Run(["check-in", "missions-audit", "error"])).Code);
        host.Config["backup_store"] = "not a block";  // settings that cannot be read: nothing was sent
        Assert.Equal(2, WithService(() => host.Run(["check-in", "missions-audit", "ok"])).Code);
    }

    T WithService<T>(Func<T> run)
    {
        var shared = Alerts.Shared;
        Alerts.Shared = new HttpClient(service);
        try { return run(); }
        finally { Alerts.Shared = shared; }
    }

    static string[] Lines(StringWriter w) => w.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
}
