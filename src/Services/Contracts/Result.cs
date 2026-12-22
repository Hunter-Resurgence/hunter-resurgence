namespace Resurgence.Services;

/// <summary>Outcome of an action; <see cref="Error"/> is a localisation key the page shows, <see cref="Link"/> an address its message offers (a refused start of a launcher that is too old: the download page). <see cref="Exit"/>: a refused start whose game ended with a code that names its cause; the page shows that cause's dialog in place of the text.</summary>
public sealed record Result(bool Ok, string? Error = null, string? Link = null, GameExit? Exit = null)
{
    public static readonly Result Success = new(true);
    public static Result Fail(string key, string? link = null) => new(false, key, link);
}

/// <summary>An outcome that carries what the action returned (<see cref="Value"/>, set when <see cref="Ok"/>).</summary>
public sealed record Result<T>(bool Ok, T? Value = default, string? Error = null)
{
    public static Result<T> Success(T value) => new(true, value);
    public static Result<T> Fail(string key) => new(false, default, key);
}
