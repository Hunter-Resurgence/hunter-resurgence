// A value for the closed part (docs/server.md#closed-part): the content of the file of settings.json `closed_value_file`, held in memory and given in base64 with the answer of `POST /auth/launch`.
// The server checks its size only.
using System.Security.Cryptography;

namespace Resurgence.Server;

public sealed class ClosedValue
{
    /// <summary>The largest file that is taken.</summary>
    public const int MaxBytes = 1 << 20;

    /// <summary>The value as it is given (base64), its size and the SHA-256 of its bytes (lower-case hex).</summary>
    public sealed class Held(string text, int bytes, string sha256)
    {
        public string Text => text;
        public int Bytes => bytes;
        public string Sha256 => sha256;
    }

    readonly Lock gate = new();  // the setter and Look: a file read for a setting that was just removed must not stay held
    volatile string? source;
    volatile Held? current;
    (string, DateTime, long)? read;  // the file the value was read from: path, time and size
    (string, DateTime, long)? seen;  // the file as the look before found it
    string? said;  // the fault logged last
    bool alerted, looked;

    /// <summary>The file, from settings.json; null: the setting is not set, and there is no value. Another file leaves the value held until it is read.</summary>
    public string? Source
    {
        get => source;
        set
        {
            lock (gate)
                if ((source = value) is null) (current, read, seen, said, alerted) = (null, null, null, null, false);
        }
    }

    public Held? Current => current;

    /// <summary>Reads the file when it is not the one held (its path, time or size): at the start, and then every few seconds (<see cref="GmBonusWatch"/>), never for a request.
    /// The first look (the server's start) reads it at once; a later one only when the look before found the same time and size, so that a file being written is not taken while they change.
    /// A file that is missing, empty or too large, or that gives another size than it shows (a link), leaves the value held, with one log line that says why. <paramref name="alert"/> is told once when there is no value.</summary>
    public void Look(Action<string> log, Action<string>? alert)
    {
        lock (gate)
        {
            var first = !looked;
            looked = true;
            if (source is not { } path) return;
            var fault = Read(path, first, log);
            if (fault == Unsettled) return;  // the next look tells
            if (fault is not null && fault != said) log($"closed_value_file: {fault}: {path}, {(current is null ? "there is no value" : "the value read before stays")}");
            said = fault;
            if (current is not null) alerted = false;
            else if (!alerted)
            {
                alerted = true;
                alert?.Invoke(Alerts.Text("\u26A0\uFE0F", "No value for the closed part", "admin closed-value", ("reason", fault)));
            }
        }
    }

    const string Unsettled = "";

    /// <summary>Null when the file's value is held, <see cref="Unsettled"/> when it is to be read at the next look, else why it is not held.</summary>
    string? Read(string path, bool first, Action<string> log)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                seen = null;
                return "missing";
            }
            var stamp = (path, file.LastWriteTimeUtc, file.Length);
            var settled = first || stamp == seen;
            seen = stamp;
            if (stamp == read) return null;
            if (file.Length > MaxBytes) return "larger than 1 MiB";
            byte[] bytes;
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length != file.Length) return "its size is not the one the file shows (a link?)";
                if (stream.Length == 0) return "empty";
                if (!settled) return Unsettled;
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
            file.Refresh();
            if (!file.Exists || (path, file.LastWriteTimeUtc, file.Length) != stamp) return "changed while it was read";
            current = new(Convert.ToBase64String(bytes), bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            read = stamp;
            log($"closed_value_file: {bytes.Length} bytes read from {path}");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"not read ({e.GetType().Name})";
        }
    }
}

public sealed partial class State
{
    public ClosedValue ClosedValue { get; } = new();
}
