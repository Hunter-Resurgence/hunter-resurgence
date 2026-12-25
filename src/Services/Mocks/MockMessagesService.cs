namespace Resurgence.Services.Mocks;

/// <summary>
/// Conversations kept per circuit (the website) or per run (the launcher). Mock "messages:unread" starts with one unread conversation, "messages:incoming" lets a message
/// arrive five seconds after the start. The server's rules: only a friend (the mock's three) or a hunter already in a conversation gets a message; a hunter named like "nobody" does not exist,
/// "Hunter01" is oneself, a name starting with "stranger" is no friend, one starting with "slow" has the player over the rate limit, a text of over 1,024 characters is too long and a name starting with
/// "error" makes the send fail. "messages:notice" is the live site's inbox: the server's notice conversation first, which cannot be answered, then the others ("messages:notice-empty": none);
/// "messages:many" has 31 conversations and a thread with the longest texts a restored one holds; "messages:empty" none; "messages:blocked" has Ranger_Test blocked.
/// </summary>
public sealed class MockMessagesService(string? mock = null) : IMessagesService
{
    static readonly Message[] Seed = [new(false, "Most recent message.", TimeSpan.FromMinutes(1), 1), new(true, "A reply in the same thread.", TimeSpan.FromHours(1)), new(false, "Placeholder text used only to show the thread layout.", TimeSpan.FromDays(1), 2)];

    /// <summary>The players the player may write to without a conversation: the mock's friends (<see cref="MockFriendsService"/>).</summary>
    static readonly string[] Friends = ["Ranger_Test", "Moss_Walker", "Hunter02"];

    /// <summary>The notice sender's picture: this site's own stock copy (the live site's reply names it on its host).</summary>
    static readonly string SenderPicture = Avatars.Slot("/images/avatars/256/10000000.png");

    static readonly string Longest = string.Concat(Enumerable.Repeat("This is a long message of exactly one thousand and twenty-four characters, written to see how the box holds it. ", 10))[..1024];

    readonly List<Conversation> conversations = Conversations(mock);
    readonly Dictionary<string, List<Message>> threads = Threads(mock);
    readonly DateTime started = DateTime.UtcNow;

    static List<Conversation> Conversations(string? mock)
    {
        if (mock is "messages:empty" or "messages:notice-empty") return [];
        var notice = mock?.StartsWith("messages:notice", StringComparison.Ordinal) == true;
        var many = mock is "messages:many" or "messages:notice-many";
        List<Conversation> list =
            [new("Moss_Walker", "Hey there. I heard you had a bit of trouble finding an animal you winged out there...", new(2026, 1, 3), mock == "messages:unread", "avatar-1000003"), new("Ranger_Test", "See you there", new(2026, 1, 1), false, "avatar-1000008", Blocked: mock == "messages:blocked")];
        if (notice) list.Insert(0, new("Doc", "Your backup was restored. Your account now holds the profile of the backup.", DateTime.UtcNow.AddHours(-5), true, SenderPicture, Profile: false, Key: "@notice"));
        if (many)
        {
            list.Insert(0, new("Long_Name_Hunter_2026_X", "A very long unbroken preview text that keeps going and going without any ending at all", DateTime.UtcNow.AddDays(-1), false, "avatar-1000011"));
            for (var i = 0; i < 28; i++) list.Add(new($"Hunter_{i + 1:00}", i % 3 == 0 ? "Ok" : "Are you coming to the reserve tonight? I found a good spot", DateTime.UtcNow.AddDays(-30 - i * 9), false, "avatar-100000" + i % 10));
        }
        return list;
    }

    static Dictionary<string, List<Message>> Threads(string? mock)
    {
        Dictionary<string, List<Message>> threads = [];
        if (mock is "messages:notice" or "messages:notice-many")
            threads["@notice"] = [new(false, "Your backup was restored. Your account now holds the profile of the backup. Questions? Ask on the Discord server.", TimeSpan.FromHours(5)),
                new(false, "The server restarts tonight at 20:00 UTC for about ten minutes. Finish your hunt before then.", TimeSpan.FromDays(3)), new(false, "Your backup could not be restored: it holds only pictures.", TimeSpan.FromDays(40))];
        if (mock is "messages:many" or "messages:notice-many")
            threads["Moss_Walker"] = [new(false, Longest, TimeSpan.FromHours(2)), new(true, "Ok", TimeSpan.FromHours(3)),
                new(false, new string('W', 70) + "ordsWithoutAnySpaceInThemAtAll", TimeSpan.FromDays(2)), new(true, "Yes", TimeSpan.FromDays(400))];
        return threads;
    }

    bool arrived;

    /// <summary>How long after the start the "messages:incoming" message arrives; a test shortens it.</summary>
    public TimeSpan Arrival { get; set; } = TimeSpan.FromSeconds(5);

    public event Action? Changed;

    // a hunter who is not a conversation yet shows the same sample thread as the first two
    List<Message> Thread(string handle) => threads.TryGetValue(handle, out var t) ? t : threads[handle] = [.. Seed];

    void Arrive()
    {
        if (mock != "messages:incoming" || arrived || DateTime.UtcNow - started < Arrival) return;
        arrived = true;
        Thread("Ranger_Test").Insert(0, new(false, "Are you coming tonight?", TimeSpan.Zero));
        Replace("Ranger_Test", c => c with { Last = "Are you coming tonight?", When = DateTime.UtcNow, Unread = true });
    }

    void Replace(string handle, Func<Conversation, Conversation> change)
    {
        var i = conversations.FindIndex(c => c.Id == handle);
        if (i >= 0) conversations[i] = change(conversations[i]);
    }

    public Task<IReadOnlyList<Conversation>> ConversationsAsync()
    {
        Arrive();
        return Task.FromResult<IReadOnlyList<Conversation>>(conversations.OrderByDescending(c => c.When).ToList());
    }

    public Task<IReadOnlyList<Message>> ThreadAsync(string handle)
    {
        Arrive();
        return Task.FromResult<IReadOnlyList<Message>>(Thread(handle).ToList());
    }

    public Task MarkReadAsync(string handle)
    {
        Replace(handle, c => c with { Unread = false });
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task<Result> SendAsync(string handle, string text)
    {
        if (handle.StartsWith("nobody", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(Result.Fail("Msg.NoUser"));
        if (handle == "Hunter01") return Task.FromResult(Result.Fail("Msg.Self"));
        if (handle.StartsWith("error", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(Result.Fail("Msg.Failed"));
        if (text.Length > 1024) return Task.FromResult(Result.Fail("Msg.TooLong"));
        if (handle.StartsWith("slow", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(Result.Fail("Msg.Rate"));
        if (!conversations.Any(c => c.Handle == handle) && !Friends.Contains(handle, StringComparer.OrdinalIgnoreCase)) return Task.FromResult(Result.Fail("Msg.NotFriend"));
        // the sample thread of a new hunter is not part of a conversation that starts here
        if (!conversations.Any(c => c.Handle == handle)) { threads[handle] = []; conversations.Add(new(handle, text, DateTime.UtcNow, false)); }
        else Replace(handle, c => c with { Last = text, When = DateTime.UtcNow });
        Thread(handle).Insert(0, new(true, text, TimeSpan.Zero));
        return Task.FromResult(Result.Success);
    }

    public Task<Result> BlockAsync(string handle, bool on)
    {
        Replace(handle, c => c with { Blocked = on });
        return Task.FromResult(Result.Success);
    }

    public Task<Result> ReportAsync(long id, string? reason) => Task.FromResult(Result.Success);
}
