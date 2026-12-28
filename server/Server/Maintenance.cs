// A planned downtime (docs/server.md#planned-downtime): one row of `maintenance`, written by `admin maintenance` and read at every heartbeat, so it takes effect in a running server without a restart.
// A player in a hunt gets an `update 3` toast at 30, 10, 5 and 1 minute before it, and GET /maintenance (MaintenanceApi.cs) feeds the banner of the website and the launcher.
using System.Globalization;

namespace Resurgence.Server;

/// <summary>The announced time (Unix seconds), the expected length in minutes and the operator's note, when given.</summary>
public sealed record PlannedDowntime(long At, long? Minutes, string? Note);

public static class Maintenance
{
    // one row at most; not in PlayerTables: it belongs to no account. Run at every start, guarded by IF NOT EXISTS only (no schema number)
    public const string Table = "CREATE TABLE IF NOT EXISTS maintenance (at INTEGER NOT NULL, minutes INTEGER, note TEXT);";

    public const int MaxNote = 200, MaxMinutes = 24 * 60;

    /// <summary>Minutes before the time at which a hunting player is told, each once.</summary>
    static readonly int[] Notices = [30, 10, 5, 1];

    /// <summary>The announced downtime that has not started yet (the time is after <paramref name="now"/>), else null.</summary>
    public static PlannedDowntime? Planned(Db con, long now) =>
        con.Rows("SELECT at, minutes, note FROM maintenance WHERE at > ?", now).FirstOrDefault() is { } r ? new((long)r[0], r[1] as long?, r[2] as string) : null;

    /// <summary>The nearest of 30, 10, 5 and 1 that the time <paramref name="at"/> is within at <paramref name="now"/>, null while it is further off.</summary>
    public static int? NoticeLevel(long at, long now) => Notices.Where(n => at - now <= n * 60L).Select(n => (int?)n).Min();

    /// <summary>The two lines of the toast, in the language of <see cref="MissionTexts.Code"/>; the minutes are rounded up.</summary>
    public static string ToastText(string? lang, long at, long now) =>
        string.Format(CultureInfo.InvariantCulture, Toasts.GetValueOrDefault(MissionTexts.Code(lang) ?? "", English), (at - now + 59) / 60, DateTimeOffset.FromUnixTimeSeconds(at).ToString("HH:mm", CultureInfo.InvariantCulture));

    // {0}: the minutes left, {1}: the time (UTC, HH:mm). Machine made like the other texts we translate.
    const string English = "Server maintenance in {0} min\nFinish your hunt: it will be cut at {1} UTC";

    static readonly Dictionary<string, string> Toasts = new()
    {
        ["cs"] = "Údržba serveru za {0} min\nDokončete lov: v {1} UTC bude přerušen",
        ["da"] = "Servervedligeholdelse om {0} min\nAfslut din jagt: den afbrydes kl. {1} UTC",
        ["de"] = "Serverwartung in {0} Min.\nBeenden Sie Ihre Jagd: Um {1} UTC wird sie unterbrochen",
        ["es"] = "Mantenimiento del servidor en {0} min\nTermina tu caza: se cortará a las {1} UTC",
        ["fi"] = "Palvelinhuolto {0} min kuluttua\nLopeta metsästys: se katkeaa klo {1} UTC",
        ["fr"] = "Maintenance du serveur dans {0} min\nTerminez votre chasse : elle sera coupée à {1} UTC",
        ["hu"] = "Szerverkarbantartás {0} perc múlva\nFejezd be a vadászatot: {1} UTC-kor megszakad",
        ["it"] = "Manutenzione del server tra {0} min\nFinisci la caccia: verrà interrotta alle {1} UTC",
        ["nb"] = "Servervedlikehold om {0} min\nAvslutt jakten: den avbrytes kl. {1} UTC",
        ["nl"] = "Serveronderhoud over {0} min\nRond je jacht af: ze wordt om {1} UTC onderbroken",
        ["pl"] = "Konserwacja serwera za {0} min\nZakończ polowanie: zostanie przerwane o {1} UTC",
        ["pt-BR"] = "Manutenção do servidor em {0} min\nTermine sua caça: ela será interrompida às {1} UTC",
        ["pt-PT"] = "Manutenção do servidor dentro de {0} min\nTermine a sua caçada: será interrompida às {1} UTC",
        ["ro"] = "Mentenanță server în {0} min\nTerminați vânătoarea: va fi întreruptă la {1} UTC",
        ["ru"] = "Техобслуживание сервера через {0} мин\nЗакончите охоту: она прервётся в {1} UTC",
        ["sl"] = "Vzdrževanje strežnika čez {0} min\nKončaj lov: prekinjen bo ob {1} UTC",
        ["sv"] = "Serverunderhåll om {0} min\nAvsluta jakten: den avbryts kl. {1} UTC",
        ["tr"] = "Sunucu {0} dk sonra geçici olarak kapanacak\nAv {1} UTC'de kesilecek: daha önce bitirin",
    };

    public const string Usage = """
        Usage: admin maintenance --at <UTC time> [--minutes <expected length>] [--note "<text>"]
               admin maintenance --cancel
               admin maintenance
        --at is an ISO time such as 2026-12-10T11:05:00Z (no zone means UTC) or HH:mm for today (UTC); it must be in the future. --minutes (1 to 1440) and --note (up to 200 characters) are shown on the banners.
        Without options the command says what is announced. A running server shows the change at its next heartbeat; no restart.
        """;

    /// <summary>Runs the command (the words after `admin maintenance`) at <paramref name="now"/>; 0 when it did what was asked. <paramref name="open"/> is called only once the words are accepted, so a usage error never opens the database.</summary>
    public static int Run(string[] a, Func<Store> open, long now, TextWriter output, TextWriter error)
    {
        string? at = null, minutes = null, note = null;
        var cancel = false;
        for (var i = 0; i < a.Length; i++)
            switch (a[i])
            {
                case "--cancel": cancel = true; break;
                case "--at" when i + 1 < a.Length: at = a[++i]; break;
                case "--minutes" when i + 1 < a.Length: minutes = a[++i]; break;
                case "--note" when i + 1 < a.Length: note = a[++i].Trim(); break;
                default: return Fail(error, Usage);
            }
        if (cancel && (at, minutes, note) != (null, null, null)) return Fail(error, Usage);
        if (at is null && (minutes is not null || note is not null)) return Fail(error, Usage);
        long time = 0;
        long? length = null;
        if (at is not null)
        {
            if (TimeOnly.TryParseExact(at, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
                time = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.Date + clock.ToTimeSpan(), TimeSpan.Zero).ToUnixTimeSeconds();
            else if (DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                time = parsed.ToUnixTimeSeconds();
            else
                return Fail(error, "--at: an ISO time such as 2026-12-10T11:05:00Z, or HH:mm for today (UTC)");
            if (time <= now) return Fail(error, $"--at {At(time)} UTC is in the past (it is {At(now)} UTC now): nothing changed");
            if (minutes is not null)
            {
                if (!long.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out var m) || m is < 1 or > MaxMinutes) return Fail(error, $"--minutes: a whole number from 1 to {MaxMinutes}");
                length = m;
            }
            if (note is { Length: > MaxNote }) return Fail(error, $"--note is over {MaxNote} characters");
        }
        using var con = open().Open();
        if (cancel)
        {
            output.WriteLine(con.Exec("DELETE FROM maintenance") > 0 ? "maintenance cancelled: no more notices" : "no maintenance was announced");
            return 0;
        }
        if (at is null)
        {
            output.WriteLine(Planned(con, now) is { } p ? Describe(p, now) : "no maintenance announced");
            return 0;
        }
        con.Begin();
        con.Exec("DELETE FROM maintenance");
        con.Exec("INSERT INTO maintenance (at, minutes, note) VALUES (?, ?, ?)", time, length, note is { Length: > 0 } ? note : null);
        con.Commit();
        output.WriteLine($"announced: {Describe(new(time, length, note), now)}");
        return 0;
    }

    static string At(long time) => DateTimeOffset.FromUnixTimeSeconds(time).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    static string Describe(PlannedDowntime p, long now) =>
        $"{At(p.At)} UTC (in {(p.At - now + 59) / 60} min){(p.Minutes is { } m ? $", about {m} min" : "")}{(p.Note is { } n ? $", note: {n}" : "")}";

    static int Fail(TextWriter error, string message)
    {
        error.WriteLine(message);
        return 1;
    }
}
