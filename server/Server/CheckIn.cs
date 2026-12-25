// "I ran" for the daily jobs (`backup --offsite`, the host's audit script): a check-in of the error tracking service's cron monitors, so it can tell the operator when a job fails or is silent (docs/deploy.md#monitoring).
// One GET to the host of sentry_dsn, not the SDK: the commands and the backup never start it.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public static class CheckIn
{
    public static TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(20);  // between the tries; tests shorten it

    /// <summary>`check-in &lt;monitor&gt; ok|error`: 0 sent, or no sentry_dsn; 1 wrong usage; 2 not sent.</summary>
    public static int Command(IReadOnlyList<string> args, JsonObject cfg, TextWriter output, TextWriter error, HttpClient? http = null)
    {
        if (args is not [{ Length: >= 1 and <= 50 } monitor, "ok" or "error"] || !monitor.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-'))
        {
            error.WriteLine("usage: check-in <monitor: a-z, 0-9, _ and -, at most 50> ok|error");
            return 1;
        }
        if ((string?)cfg["sentry_dsn"] is null or "") output.WriteLine($"check-in {monitor}: nothing sent, settings.json has no sentry_dsn");
        return Send(cfg, monitor, args[1] == "ok", output, error, http) ? 0 : 2;
    }

    /// <summary>One check-in, tried up to 3 times. False when it was not sent; true when it was, or there is no sentry_dsn. Never throws, and never writes the address or the key.
    /// The service answers 202 for a monitor it does not know and drops it, so `sent` does not prove that anything watches.</summary>
    public static bool Send(JsonObject cfg, string monitor, bool ok, TextWriter output, TextWriter error, HttpClient? http = null)
    {
        if ((string?)cfg["sentry_dsn"] is not { Length: > 0 } dsn) return true;
        var status = ok ? "ok" : "error";
        var why = "";
        for (var tries = 0; tries < 3; tries++)
        {
            if (tries > 0) Thread.Sleep(Pause);
            try
            {
                var address = Address(dsn, (string?)cfg["sentry_environment"], monitor, status);
                // Task.Run: as in DbBackup.Upload, a blocking wait on a caller's synchronization context (a test runner's) could deadlock
                using var reply = Task.Run(() => (http ?? Alerts.Shared).GetAsync(address)).GetAwaiter().GetResult();
                if (reply.IsSuccessStatusCode)
                {
                    output.WriteLine($"check-in {monitor} {status}: sent");
                    return true;
                }
                why = $"HTTP {(int)reply.StatusCode}";
            }
            catch (Exception e) { why = e.GetType().Name; }  // never the message: it may quote the address
        }
        error.WriteLine($"check-in {monitor} {status} not sent: {why}");
        return false;
    }

    // https://<key>@<host>/<path>/<project> gives https://<host>/<path>/api/<project>/cron/<monitor>/<key>/
    static string Address(string dsn, string? environment, string monitor, string status)
    {
        var uri = new Uri(dsn);
        var path = uri.AbsolutePath.TrimEnd('/');
        var last = path.LastIndexOf('/');
        var key = uri.UserInfo.Split(':')[0];  // a DSN of the old form also holds a secret, which is not sent
        var env = environment is { Length: > 0 } e ? e : ErrorReports.DefaultEnvironment;
        return $"https://{uri.Authority}{path[..last]}/api/{path[(last + 1)..]}/cron/{monitor}/{key}/?status={status}&environment={Uri.EscapeDataString(env)}";
    }
}
