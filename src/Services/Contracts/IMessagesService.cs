namespace Resurgence.Services;

/// <param name="Avatar">The slot or link of the partner's picture (<see cref="Avatars.Slot"/>).</param>
/// <param name="Profile">Whether the partner is a player with a profile to link to (the server's notice sender is not, and cannot be answered).</param>
/// <param name="Blocked">Whether the player blocked the partner: what they send is not delivered.</param>
/// <param name="Key">What <see cref="IMessagesService"/> takes for the conversation when it is not the handle (the server's notices: no handle can be the key); null: the handle.</param>
public sealed record Conversation(string Handle, string Last, DateTime When, bool Unread, string Avatar = Avatars.Default, bool Profile = true, bool Blocked = false, string? Key = null)
{
    /// <summary>The conversation as the service's calls and the page's address name it.</summary>
    public string Id => Key ?? Handle;
}

/// <summary>One message of a thread, newest first; <see cref="Ago"/> is how long ago it was sent. <see cref="Id"/> is the number the server gave a message the player received from a player (0: none, it cannot be reported).</summary>
public sealed record Message(bool Mine, string Text, TimeSpan Ago, long Id = 0);

public interface IMessagesService
{
    /// <summary>Raised when a conversation was marked read, so the status bar reads the unread count again at once.</summary>
    event Action? Changed;

    /// <summary>The conversations, newest first.</summary>
    Task<IReadOnlyList<Conversation>> ConversationsAsync();
    /// <param name="handle">The conversation's <see cref="Conversation.Id"/>.</param>
    Task<IReadOnlyList<Message>> ThreadAsync(string handle);
    /// <summary>Opening a thread reads it: the unread mark of the conversation is gone; raises <see cref="Changed"/>.</summary>
    Task MarkReadAsync(string handle);
    /// <summary>Sends a message to a friend; the error key is Msg.NoUser, Msg.Self, Msg.NotFriend, Msg.TooLong, Msg.Rate or Msg.Failed. A friend who blocked the player gets nothing and the player is told it was sent.</summary>
    Task<Result> SendAsync(string handle, string text);
    /// <summary>Blocks the partner (what they send is dropped, they are not told) or lifts the block.</summary>
    Task<Result> BlockAsync(string handle, bool on);
    /// <summary>Reports a message the player received (its <see cref="Message.Id"/>): the operator keeps its text and the <paramref name="reason"/> code (<c>spam</c>, <c>abuse</c>, <c>threat</c>, <c>other</c>; null: none).</summary>
    Task<Result> ReportAsync(long id, string? reason);
}
