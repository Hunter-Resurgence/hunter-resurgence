using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>The dev-mode messages, friends, account and session: what a page does stays done for as long as the service lives, and each change raises its event.</summary>
public class MockSocialServicesTests
{
    [Fact]
    public async Task TheConversationsAreNewestFirstAndAnUnreadOneIsReadByOpeningIt()
    {
        var messages = new MockMessagesService("messages:unread");
        var changed = 0;
        messages.Changed += () => changed++;

        var before = await messages.ConversationsAsync();
        Assert.Equal(["Moss_Walker", "Ranger_Test"], before.Select(c => c.Handle));
        Assert.Equal([true, false], before.Select(c => c.Unread));

        await messages.MarkReadAsync("Moss_Walker");

        Assert.All(await messages.ConversationsAsync(), c => Assert.False(c.Unread));
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task AHunterWhoIsNotAConversationYetShowsTheSampleThreadAndASendStartsItsOwn()
    {
        var messages = new MockMessagesService();
        Assert.Equal(3, (await messages.ThreadAsync("Hunter02")).Count);

        Assert.True((await messages.SendAsync("Hunter02", "Hello there")).Ok);

        var thread = await messages.ThreadAsync("Hunter02");
        Assert.Equal([(true, "Hello there")], thread.Select(m => (m.Mine, m.Text)));
        var conversation = (await messages.ConversationsAsync())[0];
        Assert.Equal(("Hunter02", "Hello there", false), (conversation.Handle, conversation.Last, conversation.Unread));
    }

    [Fact]
    public async Task AMessageToAnExistingConversationGoesFirstInItsThreadAndOnTopOfTheList()
    {
        var messages = new MockMessagesService();

        await messages.SendAsync("Ranger_Test", "See you");

        var thread = await messages.ThreadAsync("Ranger_Test");
        Assert.Equal((4, true, "See you"), (thread.Count, thread[0].Mine, thread[0].Text));
        var top = (await messages.ConversationsAsync())[0];
        Assert.Equal(("Ranger_Test", "See you"), (top.Handle, top.Last));
        Assert.Equal(2, (await messages.ConversationsAsync()).Count);
    }

    [Theory]
    [InlineData("nobody_here", "Msg.NoUser")]
    [InlineData("NOBODY", "Msg.NoUser")]
    [InlineData("Hunter01", "Msg.Self")]
    [InlineData("error_x", "Msg.Failed")]
    [InlineData("stranger_x", "Msg.NotFriend")]
    [InlineData("slow_x", "Msg.Rate")]
    public async Task ASendToAHunterWhoCannotReceiveItFailsWithTheReasonsKey(string handle, string key)
    {
        var messages = new MockMessagesService();

        Assert.Equal(Result.Fail(key), await messages.SendAsync(handle, "Hi"));

        Assert.Equal(2, (await messages.ConversationsAsync()).Count);
    }

    [Fact]
    public async Task OnlyAFriendOrAHunterInAConversationCanBeWrittenToAndATextOverTheCapIsTooLong()
    {
        var messages = new MockMessagesService();

        Assert.Equal(Result.Fail("Msg.NotFriend"), await messages.SendAsync("Pine_Walker", "Hi"));
        Assert.Equal(Result.Fail("Msg.TooLong"), await messages.SendAsync("Ranger_Test", new string('x', 1025)));
        Assert.Equal(Result.Success, await messages.SendAsync("Ranger_Test", new string('x', 1024)));
        Assert.Equal(Result.Success, await messages.SendAsync("hunter02", "A friend with no conversation yet"));
        Assert.Equal(3, (await messages.ConversationsAsync()).Count);
    }

    [Fact]
    public async Task ABlockIsKeptOnTheConversationAndLifted()
    {
        var messages = new MockMessagesService();

        Assert.Equal(Result.Success, await messages.BlockAsync("Moss_Walker", true));
        Assert.Equal([true, false], (await messages.ConversationsAsync()).Select(c => c.Blocked));
        await messages.BlockAsync("Moss_Walker", false);
        Assert.DoesNotContain(await messages.ConversationsAsync(), c => c.Blocked);
    }

    [Fact]
    public async Task TheFriendsAreThreeWithOneOnlineAndASearchNeverListsOneself()
    {
        var friends = new MockFriendsService();

        Assert.Equal([("Ranger_Test", true), ("Moss_Walker", false), ("Hunter02", false)], (await friends.FriendsAsync()).Select(f => (f.Handle, f.Online)));
        var found = (await friends.SearchAsync("HUNTER"))!;
        Assert.DoesNotContain("Hunter01", found.Select(f => f.Handle));
        Assert.Equal(["Hunter02", "Hunter03", "Hunter04"], found.Select(f => f.Handle).Order());
    }

    [Fact]
    public async Task ARequestSentIsPendingOnceAndNeverForAFriend()
    {
        var friends = new MockFriendsService();

        await friends.SendRequestAsync("Pine_Walker");
        await friends.SendRequestAsync("Pine_Walker");
        await friends.SendRequestAsync("Moss_Walker");

        Assert.Equal(["Pine_Walker"], await friends.PendingAsync());
    }

    [Fact]
    public async Task AcceptingARequestMakesAFriendAndDecliningDropsItAndRemovingDropsAFriend()
    {
        var friends = new MockFriendsService("friends:requests");
        Assert.Equal(["Quiet_Buck", "Grey_Falcon", "North_Oak"], (await friends.RequestsAsync()).Select(r => r.Handle));

        await friends.AcceptAsync("Quiet_Buck");
        await friends.DeclineAsync("Grey_Falcon");
        await friends.RemoveAsync("Moss_Walker");

        Assert.Equal(["North_Oak"], (await friends.RequestsAsync()).Select(r => r.Handle));
        Assert.Equal(["Ranger_Test", "Hunter02", "Quiet_Buck"], (await friends.FriendsAsync()).Select(f => f.Handle));
    }

    [Fact]
    public async Task AnAvatarChoiceIsKeptAndTellsThePages()
    {
        var account = new MockAccountService();
        var changed = 0;
        account.Changed += () => changed++;
        var choices = await account.AvatarsAsync();

        Assert.Equal((55, 1), (choices.Count(c => !c.Locked), choices.Count(c => c.Locked)));
        await account.SetAvatarAsync("avatar-12");

        Assert.Equal("avatar-12", (await account.AccountAsync()).Avatar);
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task AHeaderPictureOfTheUnlockedOnesIsChosenAndEmptyGoesBackToTheDefault()
    {
        var account = new MockAccountService();
        Assert.Null((await account.HeaderPicturesAsync()).Current);

        Assert.True((await account.SetHeaderPictureAsync("species_2.png")).Ok);
        Assert.Equal("species_2.png", (await account.HeaderPicturesAsync()).Current);
        Assert.Equal(Result.Fail("Store.Oops"), await account.SetHeaderPictureAsync("nope.png"));
        Assert.Equal("species_2.png", (await account.HeaderPicturesAsync()).Current);
        Assert.True((await account.SetHeaderPictureAsync("")).Ok);
        Assert.Null((await account.HeaderPicturesAsync()).Current);
    }

    [Theory]
    [InlineData("ab", "invalid")]
    [InlineData("has space", "invalid")]
    [InlineData("-leading", "invalid")]
    [InlineData("Hunter01", "same")]
    [InlineData("Taken_Name", "taken")]
    public async Task ARenameThatCannotBeDoneSaysWhyAndChangesNothing(string handle, string status)
    {
        var account = new MockAccountService();

        Assert.Equal(new RenameOutcome(status), await account.RenameAsync(handle, false));

        Assert.Equal("Hunter01", (await account.NameChangeAsync())!.Handle);
    }

    [Fact]
    public async Task ACheckedRenameChangesNothingAnAppliedOneKeepsTheFormerNameAndTheNextWaitsThirtyDays()
    {
        var account = new MockAccountService();
        var changed = 0;
        account.Changed += () => changed++;

        Assert.Equal(new RenameOutcome("ok"), await account.RenameAsync(" Pine_Walker ", true));
        Assert.Equal("Hunter01", (await account.NameChangeAsync())!.Handle);

        var applied = await account.RenameAsync("Pine_Walker", false);
        Assert.True(applied.Applied);
        Assert.InRange((applied.NextAt!.Value - DateTimeOffset.UtcNow).TotalDays, 29.9, 30);
        var state = (await account.NameChangeAsync())!;
        Assert.Equal(("Pine_Walker", "Hunter01"), (state.Handle, state.Formerly));
        Assert.Equal(1, changed);

        var again = await account.RenameAsync("Another_Name", false);
        Assert.Equal(("cooldown", false), (again.Status, again.Applied));
        Assert.Equal(state.NextAt, again.Until);
    }

    [Fact]
    public async Task TheUnitsAndTimeZoneChoicesTellThePages()
    {
        var account = new MockAccountService();
        var changed = 0;
        account.Changed += () => changed++;

        Assert.True((await account.SetImperialAsync(true)).Ok);
        Assert.True((await account.SetTimeZoneAsync("Europe/Paris")).Ok);

        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task ABannedPlayerIsLiftedOnceAndAnUnknownOneFails()
    {
        var account = new MockAccountService();
        var bans = await account.GameBansAsync();
        Assert.Equal(["Hunter04", "Hunter02"], bans.Select(b => b.Handle));

        Assert.True((await account.UnbanAsync("Hunter04")).Ok);

        Assert.Equal(["Hunter02"], (await account.GameBansAsync()).Select(b => b.Handle));
        Assert.Equal(Result.Fail("Store.Oops"), await account.UnbanAsync("Hunter04"));
    }

    [Fact]
    public async Task TheSessionSignsInWithSteamAtOnceAndOutAgainAndEachChangeTellsTheShell()
    {
        var session = new MockSessionService();
        var changed = 0;
        session.Changed += () => changed++;

        await session.SignOutAsync();
        Assert.Null(await session.CurrentAsync());
        Assert.True((await session.SignInWithBrowserAsync()).Ok);
        Assert.Equal("Hunter01", (await session.CurrentAsync())!.Handle);
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task ARegisteredAccountHasNoHandleUntilItPicksOneAndATakenNameFails()
    {
        var session = new MockSessionService();
        session.SignUp();
        Assert.Equal("", (await session.CurrentAsync())!.Handle);

        Assert.Equal(Result.Fail("Signup.P1.Taken"), await session.SetHandleAsync("race_name"));
        Assert.True((await session.SetHandleAsync("Fresh_Name")).Ok);

        Assert.Equal("Fresh_Name", (await session.CurrentAsync())!.Handle);
    }

    [Fact]
    public async Task TheLicenseIsAcceptedUntilTheHookTakesItBackAndAcceptingGivesItAgain()
    {
        var session = new MockSessionService();
        Assert.True(await session.LicenseAcceptedAsync());

        session.RequireLicense();
        Assert.False(await session.LicenseAcceptedAsync());
        await session.AcceptLicenseAsync();

        Assert.True(await session.LicenseAcceptedAsync());
    }

    [Theory]
    [InlineData("membership", true, null, null, 74)]
    [InlineData("discord:linked", false, true, null, 7080)]
    [InlineData("discord:veteran", false, true, null, 25000)]
    [InlineData("licence:owned", false, false, "owned", 74)]
    [InlineData(null, false, false, null, 74)]
    public async Task TheDevelopmentStateOfTheSessionIsReadWhenAsked(string? mock, bool membership, bool? linked, string? licence, int score)
    {
        var session = (await new MockSessionService(() => mock).CurrentAsync())!;

        Assert.Equal((membership, licence, score), (session.Membership, session.SteamLicence, session.HunterScore));
        Assert.Equal(linked ?? false, session.DiscordLinked ?? false);
        Assert.Equal(20000, session.DiscordVeteranAt);
    }
}
