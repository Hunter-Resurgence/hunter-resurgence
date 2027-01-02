namespace Resurgence.Services;

/// <summary>Outcome of an action; <see cref="Error"/> is a localisation key the page shows, <see cref="Link"/> an address its message offers (a refused start of a launcher that is too old: the download page). <see cref="Exit"/>: a refused start whose game ended with a code that names its cause; the page shows that cause's dialog in place of the text.</summary>
public sealed record Result(bool Ok, string? Error = null, string? Link = null, GameExit? Exit = null)
{
    /// <summary>From <see cref="ILauncherBridge.StartGame"/>: whether the server's optional part of that start ran, as the <c>part</c> field of the report names it (docs/hr-core.md#the-payload); empty for a failure the report has no word for, null when none was handed over or nothing is known.</summary>
    public string? Part { get; init; }

    public static readonly Result Success = new(true);
    public static Result Fail(string key, string? link = null) => new(false, key, link);
    /// <summary>A start given up while it waited on the start's question (the launcher is closing): nothing is shown.</summary>
    public const string Declined = "Launch.Declined";
}

/// <summary>An outcome that carries what the action returned (<see cref="Value"/>, set when <see cref="Ok"/>).</summary>
public sealed record Result<T>(bool Ok, T? Value = default, string? Error = null)
{
    public static Result<T> Success(T value) => new(true, value);
    public static Result<T> Fail(string key) => new(false, default, key);
}
