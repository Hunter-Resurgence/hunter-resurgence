namespace Resurgence.Services;

/// <summary>What the pages draw for the avatar a community server names (docs/website.md#avatars): a slot name (<c>avatar-&lt;id&gt;</c> for an avatar of the game's list, docs/images.md), or the link of a
/// picture the player imported from a backup or of the notice sender (an <c>&lt;img&gt;</c>, see <c>AssetSlot</c>); the default avatar for anything else.</summary>
public static class Avatars
{
    public const string Default = "avatar-default";

    /// <summary>Where the website serves the picture of the server's notice sender: the stock copy of an id that is no avatar of the list, so it has no slot (docs/server.md#avatars).</summary>
    const string SenderPath = "/images/avatars/256/10000000.png";

    /// <summary>The server's avatar URL (<c>…/&lt;id&gt;.png</c> of the game's list, or a link on its <c>/photos/</c>) as what a page draws; <see cref="Default"/> for null or any other address.</summary>
    public static string Slot(string? url)
    {
        if (url == SenderPath) return url;  // the mock's: this site's own copy
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return Default;
        if (u.Scheme == Uri.UriSchemeHttps && (u.AbsolutePath.StartsWith("/photos/", StringComparison.Ordinal) || u.AbsolutePath == SenderPath)) return u.AbsoluteUri;
        var file = Path.GetFileName(u.AbsolutePath);
        return file.EndsWith(".png", StringComparison.Ordinal) && file[..^4] is { Length: > 0 } id && id.All(char.IsAsciiDigit) ? "avatar-" + id : Default;
    }

    /// <summary>Is <paramref name="slot"/> a link to draw as a picture (an imported picture, the notice sender's) and not the name of a slot?</summary>
    public static bool IsLink(string slot) => slot.StartsWith("https://", StringComparison.Ordinal) || slot == SenderPath || slot.StartsWith(JpegPrefix, StringComparison.Ordinal);

    /// <summary>A JPEG drawn from its bytes (<see cref="AvatarChoice.Preview"/>): the start of its <c>data:</c> address.</summary>
    public const string JpegPrefix = "data:image/jpeg;base64,";

    /// <summary>The server's id of an avatar choice (<c>avatar-&lt;id&gt;</c>) the other way: the id; null for the imported picture (a link) or anything else.</summary>
    public static string? IdOf(string slot) => slot.StartsWith("avatar-", StringComparison.Ordinal) && slot[7..] is { Length: > 0 } id && id.All(char.IsAsciiDigit) ? id : null;

    /// <summary>The server's id of an own picture's link (<c>POST /account/avatar</c>): <c>ingame</c> for the picture taken in game (<c>/photos/&lt;account&gt;/avatar-game-&lt;n&gt;.jpg</c>), else <c>imported</c>.</summary>
    public static string PictureId(string link) => link.Contains("/avatar-game-", StringComparison.Ordinal) ? "ingame" : "imported";
}
