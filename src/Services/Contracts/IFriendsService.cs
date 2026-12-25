namespace Resurgence.Services;

/// <param name="Avatar">The slot or link of the hunter's picture (<see cref="Avatars.Slot"/>).</param>
public sealed record Friend(string Handle, bool Online, string Avatar = Avatars.Default);

public interface IFriendsService
{
    Task<IReadOnlyList<Friend>> FriendsAsync();
    /// <summary>Hunters whose handle contains the text, never the signed-in hunter (the friends dropdown searches from 3 characters); null when the server refuses
    /// the search because the hunter searched too often (its hourly limit).</summary>
    Task<IReadOnlyList<Friend>?> SearchAsync(string text);
    /// <summary>Hunters who asked to be friends, by handle (the server keeps no time for a request).</summary>
    Task<IReadOnlyList<Friend>> RequestsAsync();
    /// <summary>Hunters the signed-in hunter has asked and who have not answered yet.</summary>
    Task<IReadOnlyList<string>> PendingAsync();
    Task<Result> SendRequestAsync(string handle);
    /// <summary>The hunter becomes a friend and the request is gone.</summary>
    Task<Result> AcceptAsync(string handle);
    Task<Result> DeclineAsync(string handle);
    Task<Result> RemoveAsync(string handle);
}
