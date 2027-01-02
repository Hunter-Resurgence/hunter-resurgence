using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>What <see cref="Dxvk.Prepare"/> decided for one start: <paramref name="On"/> the game runs on DXVK, <paramref name="Text"/> the state and why, for launcher.log, runs.json and the problem report; <paramref name="Blocked"/> the game must not start (the player is told to try again).</summary>
public sealed record DxvkPlan(bool On, string Text, bool Blocked = false, bool PlayersDll = false)
{
    /// <summary>The game goes through a DXVK <c>d3d9.dll</c> at this start: the launcher's (<c>On</c>), or the player's own identical one that stays in the game folder (<c>PlayersDll</c>, in a plan that is <c>On</c> false). #1679 holds the graphics file to 4x MSAA then. Any other <c>d3d9.dll</c>, even another DXVK, cannot be told from a mod's and is not capped.</summary>
    public bool RunsOnDxvk => On || PlayersDll;
}

/// <summary>
/// The Vulkan renderer (docs/launcher.md#vulkan-renderer-dxvk, #1637): DXVK's 32-bit <c>d3d9.dll</c> next to the game's exe replaces the game's Direct3D 9, which keeps a system-memory copy of every texture inside the 4 GB of the 32-bit game (on one NVIDIA card DXVK left the game about 1 GB more room).
/// Off by default (<see cref="Prefs.Dxvk"/>); on, it runs when the PC can: before each start the PC is asked for a Vulkan 1.4 device (<see cref="Vulkan.ProbeOnce"/>), the DLL shipped with the launcher is the pinned one (<see cref="Sha256"/>, the official
/// release's) and the game folder has no other <c>d3d9.dll</c>. Then the two files are put there (a <c>dxvk.conf</c> of the player's stays and DXVK runs with it); in any other case the files this launcher wrote are taken away again, and the game starts on its own Direct3D 9.
/// A game that closes while it starts with DXVK on turns it off for this PC (<see cref="Fallback"/>); the player turns it on again in the Game settings.
/// OBS Game Capture records at the size of the drawing surface, which in exclusive Fullscreen can differ from the screen (a 160x28 recording was seen; cause unknown).
/// </summary>
/// <param name="prefs">The player's choices: <see cref="Prefs.Dxvk"/>, what the fallback wrote and the record of the files written (<see cref="Prefs.DxvkWritten"/>).</param>
/// <param name="save">Writes <paramref name="prefs"/>.</param>
/// <param name="source">The folder of the launcher that holds the DLL to copy (<c>dxvk</c> next to the launcher's exe).</param>
/// <param name="data">The launcher's data folder: DXVK's own log and shader cache are written to its <c>dxvk</c> folder, not into the game folder.</param>
/// <param name="vulkan">The PC's Vulkan check; default <see cref="Vulkan.ProbeOnce"/>, given at most <see cref="ProbeWithin"/>.</param>
/// <param name="pin">The DLL that counts as DXVK's; default <see cref="Official"/> (a test has no file with that hash).</param>
/// <param name="within">How long the Vulkan check may take; default <see cref="ProbeWithin"/>.</param>
/// <param name="afterCopy">Called with the DLL's path right after it was written and before it is read back (a test damages it here).</param>
public sealed class Dxvk(Prefs prefs, Action save, string source, string data, Func<VulkanCheck>? vulkan = null, ILogger? log = null, DxvkPin? pin = null, TimeSpan? within = null, Action<string>? afterCopy = null)
{
    // A new version changes Version, Size and Sha256 here and DxvkVersion and DxvkSha256 in Resurgence.Launcher.csproj; DxvkTests compares only the two hashes.
    public const string Version = "3.2.1";
    public const string Dll = "d3d9.dll";
    public const string Conf = "dxvk.conf";

    /// <summary>Size and SHA-256 of <c>x32/d3d9.dll</c> of the official DXVK release (github.com/doitsujin/dxvk, <c>dxvk-3.2.1.tar.gz</c>). The publish checks the file it ships against the same value (<c>Resurgence.Launcher.csproj</c>, <c>DxvkSha256</c>).</summary>
    public const long Size = 8101888;
    public const string Sha256 = "A55B3977BE2D0772ACDECAB9C8DD77737CA796482CC9153EBD98E4A915BCFA99";

    public static readonly DxvkPin Official = new(Size, Sha256);

    /// <summary>The <c>dxvk.conf</c> the launcher writes: without the first line the game crashes at its start, the second keeps DXVK's own texture memory low (in MB).</summary>
    public const string ConfText = "# written by the launcher for the Vulkan renderer (DXVK); it removes this file when the renderer is off\r\ndxvk.enableDescriptorHeap = False\r\nd3d9.textureMemory = 32\r\n";

    /// <summary>How long the Vulkan check may take: a driver that hangs must not hold the start.</summary>
    public static readonly TimeSpan ProbeWithin = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether <paramref name="file"/> is exactly DXVK's <c>d3d9.dll</c> (<paramref name="pin"/>: its size and SHA-256, default <see cref="Official"/>); one that cannot be read is not. Any other <c>d3d9.dll</c> is a mod's. The bytes are read
    /// at each call, never judged by path, size and write time: a different file of the same size and time must not inherit the exemption of the file check (<see cref="CleanDlls.Foreign"/>, the extra-files prompt).
    /// </summary>
    public static bool IsDll(FileInfo file, DxvkPin? pin = null) => IsPinned(file.FullName, pin ?? Official);

    static bool IsPinned(string path, DxvkPin pin)
    {
        try { if (!File.Exists(path) || new FileInfo(path).Length != pin.Size) return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return HashOf(path)?.Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>The SHA-256 (upper-case hex) of the bytes of the file at <paramref name="path"/>, read now, and whether the file is confirmed gone (not found, or its folder). A hash of null with Gone false: it cannot be read now (locked, access denied), which says nothing of whether it is there.</summary>
    static (string? Hash, bool Gone) Read(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return (Convert.ToHexString(SHA256.HashData(s)), false);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, false); }
    }

    static string? HashOf(string path) => Read(path).Hash;

    /// <summary>Whether the bytes of the file at <paramref name="path"/>, read now, are the pinned DLL's (size and SHA-256).</summary>
    bool Matches(string path) => IsPinned(path, pin ?? Official);

    /// <summary>Deletes the file, again after 200 ms while it is held, up to <paramref name="attempts"/> times; false with the reason when it is still there.</summary>
    static bool TryDelete(string path, out string why, int attempts = 2)
    {
        why = "";
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                why = e.Message;
                if (attempt < attempts - 1) Thread.Sleep(200);
            }
        }
        return false;
    }

    static DxvkWritten? Norm(DxvkWritten w) => w.Dll is null && w.Conf is null ? null : w;

    /// <summary>Puts <paramref name="bytes"/> at <paramref name="path"/> without overwriting: the file is written to a staging file of its own next to it (created new, never over a file that is there) and moved into place. False when a file appeared there meanwhile (it is left alone).</summary>
    static bool Publish(string path, byte[] bytes)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) f.Write(bytes);
            File.Move(tmp, path, false);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Whether the file at <paramref name="path"/> is the <c>dxvk.conf</c> this launcher writes, byte for byte.</summary>
    static bool IsConf(string path)
    {
        try { return File.Exists(path) && File.ReadAllText(path) == ConfText; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static bool SameFolder(string? a, string? b) => a is not null && b is not null && string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The device the PC check picked at the last <see cref="Prepare"/>; null when none was asked (the start did not get to the check) or none fits.</summary>
    string? device;

    /// <summary>The environment DXVK runs with: its log and its shader cache go to the launcher's data folder (<c>dxvk</c>), not into the game folder; it runs on the device the PC check picked, not on the one it lists first (a hybrid laptop's old discrete GPU, #1663). DXVK matches the device name as a substring.</summary>
    public IReadOnlyDictionary<string, string> Env
    {
        get
        {
            var env = new Dictionary<string, string> { ["DXVK_LOG_PATH"] = Logs, ["DXVK_SHADER_CACHE_PATH"] = Logs };
            if (device is not null) env["DXVK_FILTER_DEVICE_NAME"] = device;
            return env;
        }
    }

    /// <summary>DXVK's log folder; created by <see cref="Prepare"/> when DXVK is on.</summary>
    public string Logs => Path.Combine(data, "dxvk");

    /// <summary>What the last <see cref="Prepare"/> decided; null before the first start of this launcher.</summary>
    public DxvkPlan? Last { get; private set; }

    /// <summary>The state for the problem report: the last start's decision, or, before a start, what the setting says.</summary>
    public string Describe() => Last?.Text ?? (prefs.Dxvk ? "on (setting), no start yet" : prefs.DxvkFallback is { } r ? $"off, fallback: {r}" : "off (setting), no start yet");

    /// <summary>
    /// Decides the coming start and makes the game folder match: DXVK's files are put there when it runs on DXVK, and taken away otherwise, but only the files this launcher wrote, in the folder it wrote them to (<see cref="Prefs.DxvkWritten"/>, by SHA-256).
    /// A <c>d3d9.dll</c> that is not DXVK's is never touched (the start is native); a <c>dxvk.conf</c> of the player's is never touched either, and the game then runs on DXVK with it. Logged, once per start. Never throws.
    /// </summary>
    public DxvkPlan Prepare(string folder)
    {
        // a fallback of the last game still removing the files (its retries take up to about 3.2 s) is waited for: two removals never run at once
        lock (gate)
        {
            var plan = Decide(folder);
            log?.LogInformation("Vulkan renderer (DXVK): {Plan}", plan.Text);
            return Last = plan;
        }
    }

    readonly object gate = new();

    DxvkPlan Decide(string folder)
    {
        device = null;
        var dll = Path.Combine(folder, Dll);
        var conf = Path.Combine(folder, Conf);
        var from = Path.Combine(source, Dll);
        // the game folder changed since the files were written: the old folder is cleaned first (what still matches there); the launcher owns nothing in this one until it writes there
        if (prefs.DxvkWritten is { } old && !SameFolder(old.Folder, folder))
        {
            Remove();
            if (prefs.DxvkWritten is not null)
            {
                // this game folder is judged on its own, and nothing in it becomes the launcher's: a DXVK DLL that is there (the player's) is what the game runs on
                const string pending = "files this launcher wrote in the earlier game folder could not be removed yet, it tries again at the next start";
                if (!Matches(dll)) return new(false, "native: " + pending);
                try { Directory.CreateDirectory(Logs); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return new(true, $"on, DXVK {Version} (this game folder has a d3d9.dll identical to DXVK's that the launcher did not write and does not own; {pending})");
            }
        }
        // not on DXVK: the launcher's files go (the DLL first, the conf only once the DLL is gone: the two are a pair). When the DLL it wrote cannot be removed (locked) both stay and this start really runs on DXVK: it is told so,
        // with DXVK's log folder set and the fallback active. A DXVK DLL of the player's own stays too, and the game then runs on it: the text says so
        DxvkPlan Native(string text)
        {
            Remove();
            if (prefs.DxvkWritten?.Dll is not null)
            {
                try { Directory.CreateDirectory(Logs); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return new(true, $"on, DXVK {Version} ({text}; the d3d9.dll the launcher wrote could not be removed, this start runs on DXVK)");
            }
            var players = Matches(dll);
            return new(false, players ? $"{text}; a d3d9.dll identical to DXVK's that the launcher did not write stays in the game folder, the game runs on it" : text, PlayersDll: players);
        }
        if (!prefs.Dxvk) return Native(prefs.DxvkFallback is { } r ? $"off, fallback: {r}" : "off, the setting is off");
        if (!Matches(from)) return Native(File.Exists(from) ? "native: the d3d9.dll shipped with this launcher is not the expected one" : "native: this launcher has no DXVK to install");
        if (File.Exists(dll) && !Matches(dll))
        {
            // a d3d9.dll that is not DXVK's: if it is the launcher's own (a write that read back differently and could not be removed then) it goes now, any other is a mod's and stays
            Remove();
            if (File.Exists(dll)) return new(false, "native: the game folder has another d3d9.dll");
        }
        var check = Probe();
        if (!check.Ok) return Native("native: " + check.Text);
        device = check.Device;
        var written = prefs.DxvkWritten is { } known ? known with { Folder = folder } : new() { Folder = folder };
        // what was written so far is recorded (a record with no file in it is none), then the start is native: the files go with it
        DxvkPlan Abort(string text)
        {
            prefs.DxvkWritten = Norm(written);
            save();
            return Native(text);
        }
        try
        {
            Directory.CreateDirectory(Logs);
            // the conf first: a DXVK without it crashes, a conf without DXVK does nothing. A conf that is there is the player's (or an older one's): it stays, even without the descriptor heap line, though the game may then crash at its start: the fallback then turns the renderer off. Never over a file that appeared meanwhile
            if (!File.Exists(conf))
            {
                var text = System.Text.Encoding.UTF8.GetBytes(ConfText);
                if (Publish(conf, text))
                {
                    if (!IsConf(conf))
                    {
                        try { File.Delete(conf); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                        return Abort("native: dxvk.conf read back from the game folder differs from what was written, it was removed");
                    }
                    written.Conf = Convert.ToHexString(SHA256.HashData(text));
                }
            }
            if (!Matches(dll))
            {
                // the bytes that are installed are the bytes that were checked against the pin, published without overwriting a file that appeared since the check above, and read back from the game folder before the game starts on them
                var bytes = FileSwap.ReadAll(from);
                if (!(pin ?? Official).Matches(bytes)) return Abort("native: the d3d9.dll shipped with this launcher is not the expected one");
                if (!Publish(dll, bytes))
                {
                    // another program put a d3d9.dll there meanwhile: it is kept and judged as before (a DXVK DLL of the player's, or another: native)
                    if (!Matches(dll)) return Abort("native: the game folder has another d3d9.dll");
                }
                else
                {
                    // ownership is recorded from the digest of the bytes just checked, before the read-back, so that a file that cannot be rolled back is still the launcher's to remove
                    written.Dll = Convert.ToHexString(SHA256.HashData(bytes));
                    prefs.DxvkWritten = written;
                    save();
                    afterCopy?.Invoke(dll);
                    if (!Matches(dll))
                    {
                        var actual = HashOf(dll);
                        // removed again after a moment (a scan that holds a new file lets go); when it still cannot be removed the game must not start on a DLL nobody checked: the record stays (with what it holds now, when
                        // that can be read), the player is told to try again, and the next start removes it
                        if (!TryDelete(dll, out var why))
                        {
                            log?.LogWarning("The d3d9.dll written to the game folder reads back differently and could not be removed, the start is stopped: {Message}", why);
                            if (actual is not null) { written.Dll = actual; prefs.DxvkWritten = written; save(); }
                            return new(false, "the d3d9.dll written to the game folder reads back differently and could not be removed, the game does not start; the launcher tries again at the next start", true);
                        }
                        written.Dll = null;
                        return Abort("native: d3d9.dll read back from the game folder differs from what was written, it was removed");
                    }
                }
            }
            var recorded = Norm(written);
            if (!Equals(recorded, prefs.DxvkWritten))
            {
                prefs.DxvkWritten = recorded;
                save();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Abort($"native: DXVK's files could not be put in the game folder ({e.GetType().Name} {e.HResult})");
        }
        return new(true, $"on, DXVK {Version}, {(IsConf(conf) ? "" : "player's dxvk.conf, ")}{check.Text}");
    }

    VulkanCheck Probe()
    {
        try
        {
            var task = Task.Run(vulkan ?? Vulkan.ProbeOnce);
            var limit = within ?? ProbeWithin;
            return task.Wait(limit) ? task.Result : new(null, 0, $"the Vulkan check did not finish within {limit.TotalSeconds:0} s");
        }
        catch (AggregateException e) { return new(null, 0, $"the Vulkan check failed ({e.InnerException?.GetType().Name})"); }
    }

    /// <summary>
    /// Takes the files this launcher wrote out of the folder it wrote them to (<see cref="DxvkWritten.Folder"/>, whatever the current game folder is): each only while its SHA-256 is the one recorded in <see cref="Prefs.DxvkWritten"/> (a
    /// <c>d3d9.dll</c> or <c>dxvk.conf</c> that is identical but was never recorded, or that the player changed, stays). The two files are a pair: the DLL goes first and the conf only once the DLL is gone, so the launcher's DLL is never
    /// left without its conf. A record is dropped only when its file is confirmed gone (not found) or changed; one whose file cannot be read now (locked, access denied), or cannot be deleted, stays, and the next start tries again. A file that cannot be read or deleted is tried 5 times, 400 ms apart (about 1.6 s; up to about 3.2 s for the two files, #1663): a game that has just ended may still hold the DLL, so call it off the UI thread.
    /// </summary>
    public void Remove()
    {
        const int RemoveTries = 5, RemoveWaitMs = 400;
        if (prefs.DxvkWritten is not { } written) return;
        if (written.Folder is not { } folder || Norm(written) is null)
        {
            prefs.DxvkWritten = null;
            save();
            return;
        }
        string? Take(string name, string? recorded)
        {
            if (recorded is null) return null;
            var path = Path.Combine(folder, name);
            // a file that the game's last process or a scanner still holds (it cannot be read or deleted) lets go within a moment: tried for about 1.6 s, then left for the next start (#1663)
            for (var attempt = 1; ; attempt++)
            {
                var (hash, gone) = Read(path);
                if (gone || hash is not null && hash != recorded) return null; // gone, or changed: not ours any more
                var why = "it could not be read";
                if (hash is not null)
                {
                    if (TryDelete(path, out why, 1))
                    {
                        log?.LogInformation("Removed {File} from the game folder", name);
                        return null;
                    }
                }
                if (attempt == RemoveTries)
                {
                    log?.LogWarning("{File} could not be removed from the game folder, it is tried again at the next start: {Message}", name, why);
                    return recorded;
                }
                Thread.Sleep(RemoveWaitMs);
            }
        }
        var dllLeft = Take(Dll, written.Dll);
        var left = new DxvkWritten { Folder = folder, Dll = dllLeft, Conf = dllLeft is null ? Take(Conf, written.Conf) : written.Conf };
        if (left.Equals(written)) return;
        prefs.DxvkWritten = Norm(left);
        save();
    }

    /// <summary>
    /// The game closed while it started with DXVK on: DXVK is turned off for this PC, with <paramref name="reason"/> kept (the Game settings show the box unchecked; checking it again clears the reason) and the files this launcher wrote removed.
    /// Logged. The caller tells the player once.
    /// </summary>
    public void Fallback(string reason)
    {
        lock (gate)
        {
            (prefs.Dxvk, prefs.DxvkFallback, prefs.CardLost) = (false, reason, null); // nothing left to offer
            save();
            Remove();
            Last = new(false, $"off, fallback: {reason}");
        }
        log?.LogWarning("Vulkan renderer (DXVK) turned off for this PC, the game closed while it started: {Reason}", reason);
        // what DXVK itself said before the game ended: the last lines of its newest log (the report holds the files, but a player who read launcher.log first needs no zip)
        if (LogTail(LogLines) is { } tail) log?.LogWarning("DXVK's own log, last lines:\n{Log}", tail);
    }

    /// <summary>
    /// Whether DXVK's own log of this start says the graphics card was lost: <c>VK_ERROR_DEVICE_LOST</c>, or DXVK gave up waiting for the card (<c>GPU likely hung</c>). DXVK names the log after the exe, starts it anew with the game and
    /// writes each line out at once, so it is read while the game runs. A log last written before <paramref name="since"/> is an earlier start's and counts as none.
    /// </summary>
    public bool CardLost(string clientExe, DateTimeOffset since)
    {
        try
        {
            using var s = new FileStream(Path.Combine(Logs, Path.GetFileNameWithoutExtension(clientExe) + "_d3d9.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (File.GetLastWriteTimeUtc(s.SafeFileHandle) < since.UtcDateTime) return false;
            using var reader = new StreamReader(s);
            while (reader.ReadLine() is { } line)
                if (line.StartsWith("err:", StringComparison.Ordinal) && (line.Contains("VK_ERROR_DEVICE_LOST", StringComparison.Ordinal) || line.Contains("GPU likely hung", StringComparison.Ordinal)))
                    return true;
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    const int LogLines = 30;

    /// <summary>The last <paramref name="lines"/> lines of the newest <c>*.log</c> in <see cref="Logs"/> (never the shader cache); null when there is none or it cannot be read. Read although the game may still hold it.</summary>
    string? LogTail(int lines)
    {
        try
        {
            var file = new DirectoryInfo(Logs).EnumerateFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (file is null) return null;
            using var s = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            s.Seek(Math.Max(0, s.Length - 64 * 1024), SeekOrigin.Begin); // lines are short: the last 64 KB hold 30 of them
            var text = new StreamReader(s).ReadToEnd().TrimEnd().Split('\n');
            return string.Join('\n', text.TakeLast(lines).Select(l => l.TrimEnd('\r')));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>The <c>d3d9.dll</c> that counts as DXVK's: its size and SHA-256 (hex, any case).</summary>
public sealed record DxvkPin(long Size, string Sha256)
{
    /// <summary>Whether <paramref name="bytes"/> are that file.</summary>
    public bool Matches(byte[] bytes) => bytes.Length == Size && Convert.ToHexString(SHA256.HashData(bytes)).Equals(Sha256, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The files the launcher wrote into a game folder for DXVK: the <paramref name="Folder"/> and the SHA-256 of each (<see cref="Prefs.DxvkWritten"/>, <c>dxvk_written</c> in launcher.json); a file that is null was not written by the launcher.</summary>
public sealed record DxvkWritten
{
    public string? Folder { get; set; }
    public string? Dll { get; set; }
    public string? Conf { get; set; }
}
