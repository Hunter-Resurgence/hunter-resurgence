namespace Resurgence.Launcher;

/// <summary>The name a direct start points the game at, in place of <c>game_web_host</c> (docs/launcher.md#direct-connection).</summary>
public static class HostName
{
    /// <summary>The longest name: the pushed length is a signed byte.</summary>
    public const int MaxLength = 127;

    /// <summary>A name the game can be pointed at: 1 to 127 characters of <c>a-z 0-9 . -</c> with a dot, without <c>dev</c> or <c>beta</c> (the game takes a host that holds either for a test server).</summary>
    public static bool Valid(string name) => name.Length is > 0 and <= MaxLength && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')
        && name.Contains('.') && !name.Contains("dev", StringComparison.Ordinal) && !name.Contains("beta", StringComparison.Ordinal);
}
