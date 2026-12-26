using Microsoft.Win32;

namespace Resurgence.Launcher;

/// <summary>
/// The result of the game's own connect request in a direct start (#1150), read from the running game's memory, never written: the HTTP status the game got (0: no reply came back) and, for a failed request, the Windows error code
/// the game keeps beside it while its error page shows (it writes that code to no log). The game client is reached from the image base through three pointers, each checked before it is followed.
/// Only a game the launcher started through the patches has a reader (<see cref="GameProcess.Read"/>), and those are started only for <see cref="ExeSha256"/> (the patches' check of the exe): any other exe is started as it is and is
/// never read. So the hash is not compared again here; it names the exe these offsets belong to, like the patches' <c>Known</c> records.
/// </summary>
/// <param name="ExeSha256">The SHA-256 of the exe this applies to (lowercase hex).</param>
/// <param name="Client">Offset from the image base of the game's pointer to its client object.</param>
/// <param name="Connection">Offset in the client object of its pointer to the connection.</param>
/// <param name="GameClient">Offset in the connection of its pointer to the game client.</param>
/// <param name="Status">Offset in the game client of its request's HTTP status; the Windows error follows it (4 bytes each).</param>
public sealed record GameConnect(string ExeSha256, uint Client, uint Connection, uint GameClient, uint Status)
{
    /// <summary>The known exe (<see cref="KnownExe"/>).</summary>
    public static readonly GameConnect Known = new(KnownExe.Sha256, Client: 16310264, Connection: 216, GameClient: 328, Status: 628);

    /// <summary>How long a direct start's game is read at most, from its start: past the game's own connect, send and receive time-outs (30, 30 and 60 s).</summary>
    public static readonly TimeSpan Within = TimeSpan.FromSeconds(150);

    /// <summary>The wait between two reads: <see cref="FastEvery"/> for the first <see cref="FastFor"/> (a failed game may exit soon after its failure), then <see cref="Every"/>.</summary>
    public static readonly TimeSpan FastEvery = TimeSpan.FromMilliseconds(50), FastFor = TimeSpan.FromSeconds(15), Every = TimeSpan.FromMilliseconds(250);

    /// <summary>The status and the error as they are now; null while a pointer on the way is null or no plausible address, or when the memory cannot be read. Never throws.</summary>
    internal ConnectResult? Raw(GameProcess game)
    {
        if (game.Read is not { } read || game.Image == 0) return null;
        try
        {
            uint? Pointer(uint at) => read(at, 4) is { } b && BitConverter.ToUInt32(b) is var p and >= 65536 and < 4294901760u ? p : null;
            if (Pointer(game.Image + Client) is not { } client || Pointer(client + Connection) is not { } connection || Pointer(connection + GameClient) is not { } gameClient) return null;
            return read(gameClient + Status, 8) is { } v ? new(BitConverter.ToInt32(v, 0), BitConverter.ToUInt32(v, 4)) : null;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { return null; }
    }

    /// <summary>A pair a finished request leaves: an HTTP status from 100 to 599 without error, or status 0 with a WinHTTP error (12001 to 12199). Anything else (both 0 before the request, the old content of a new request object) is not.</summary>
    internal static bool Finished(ConnectResult r) => r is { Status: >= 100 and <= 599, Error: 0 } or { Status: 0, Error: >= 12001 and <= 12199 };

    /// <summary>The connect result now, when <see cref="Finished"/>; null otherwise. Never throws.</summary>
    public ConnectResult? Read(GameProcess game) => Raw(game) is { } r && Finished(r) ? r : null;

    /// <summary>
    /// Reads <paramref name="game"/> until a finished result (<see cref="Finished"/>) is read twice in a row, with <paramref name="wait"/> of the given time between two reads, and returns it. A result equal to the first pair read
    /// (the request object's content when it appeared, which may be its memory's old content and does not change) counts only after another pair was read in between. When the game has exited or its object is disposed
    /// (<see cref="GameProcess.Gone"/>) the last read counts when it was finished, else null; null too once <see cref="Within"/> has passed by <paramref name="elapsed"/>. Never throws.
    /// </summary>
    public async Task<ConnectResult?> WatchAsync(GameProcess game, Func<TimeSpan> elapsed, Func<TimeSpan, Task> wait)
    {
        ConnectResult? first = null, last = null;
        var changed = false;
        while (true)
        {
            var raw = Raw(game);
            first ??= raw;
            changed |= raw is not null && raw != first;
            var now = raw is not null && Finished(raw) ? raw : null;
            if (now is not null && now == last && (changed || now != first)) return now;
            // a gone process cannot be read: its last finished read is the result
            if (game.Gone) return now ?? last;
            if (elapsed() >= Within) return null;
            last = now;
            await wait(elapsed() < FastFor ? FastEvery : Every);
        }
    }
}

/// <summary>The game's connect result (<see cref="GameConnect"/>): the HTTP status (0: no reply) and the Windows error code (0: none).</summary>
public sealed record ConnectResult(int Status, uint Error)
{
    /// <summary>The WinHTTP errors a failed connect ends with, by their code. For the game's connect, 12030 also covers a reset or close during the TLS handshake; 12175 an untrusted root, a name or date mismatch, or no common protocol or cipher (see the recorded DefaultSecureProtocols); 12029 also a WinHTTP proxy that refuses; 12002 the 30 s connect or the 60 s reply; 12180 a WinHTTP proxy setting that cannot be used.</summary>
    static readonly Dictionary<uint, string> Names = new()
    {
        [12002] = "timeout", [12007] = "name not resolved", [12029] = "cannot connect", [12030] = "connection error", [12044] = "client certificate needed",
        [12152] = "invalid server response", [12175] = "secure failure", [12180] = "proxy detection failed",
    };

    /// <summary>As runs.json records it (<c>connect_error</c>): the code and its name when known (<c>12175 secure failure</c>); null without an error.</summary>
    public string? ErrorText => Error == 0 ? null : Names.TryGetValue(Error, out var name) ? $"{Error} {name}" : $"{Error}";

    /// <summary>As the log says it: <c>status 0, Windows error 12175 (secure failure)</c>, or <c>status 200</c>.</summary>
    public string Text => Error == 0 ? $"status {Status}" : Names.TryGetValue(Error, out var name) ? $"status {Status}, Windows error {Error} ({name})" : $"status {Status}, Windows error {Error}";
}

/// <summary>
/// The PC's settings the game's WinHTTP connect depends on and the launcher's own pre-flight does not (#1150), for a direct session that did not connect, each in the 64-bit and the 32-bit registry view (the game is 32-bit and reads
/// the latter): whether a system WinHTTP proxy is set (<c>netsh winhttp</c>; its flags only, never its name or bypass list), and WinHTTP's <c>DefaultSecureProtocols</c>.
/// </summary>
public static class WinHttpSetup
{
    const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings";

    /// <summary>For example <c>proxy 64-bit none, 32-bit set; DefaultSecureProtocols 64-bit 2720, 32-bit not set</c>. Never throws.</summary>
    public static string Describe() =>
        Text(Proxy(Value(RegistryView.Registry64, Key + @"\Connections", "WinHttpSettings") as byte[]), Proxy(Value(RegistryView.Registry32, Key + @"\Connections", "WinHttpSettings") as byte[]),
            Value(RegistryView.Registry64, Key + @"\WinHttp", "DefaultSecureProtocols") as int?, Value(RegistryView.Registry32, Key + @"\WinHttp", "DefaultSecureProtocols") as int?);

    /// <summary>The proxy state of a <c>WinHttpSettings</c> value: its flags (the third 4-byte field) say direct (none) or through a proxy (set); the name after them is never read. No value: not set (direct).</summary>
    internal static string Proxy(byte[]? settings) => settings is null ? "not set" : settings.Length < 12 ? "unknown" : (settings[8] & 2) != 0 ? "set" : "none";

    /// <summary>The text of <see cref="Describe"/>: two proxy states and two numbers.</summary>
    internal static string Text(string proxy64, string proxy32, int? protocols64, int? protocols32) =>
        $"proxy 64-bit {proxy64}, 32-bit {proxy32}; DefaultSecureProtocols 64-bit {protocols64?.ToString() ?? "not set"}, 32-bit {protocols32?.ToString() ?? "not set"}";

    static object? Value(RegistryView view, string key, string name)
    {
        try
        {
            using var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view).OpenSubKey(key);
            return k?.GetValue(name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }
}
