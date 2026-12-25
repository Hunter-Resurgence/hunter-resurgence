using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

public class ServerMessagesServiceTests
{
    sealed class Fake(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    static ServerMessagesService Make(HttpMessageHandler handler, string? session = "abc") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = session, Host = "site.test" }, NullLogger<ServerMessagesService>.Instance);

    [Fact]
    public async Task TheConversationsAndTheThreadAreTheAccountsOnTheServer()
    {
        var fake = new Fake(HttpStatusCode.OK, """{"conversations":[{"handle":"Fern","preview":"see you","ts":1700000200,"unread":true,"avatar":"https://site.test/photos/9/avatar.jpg"}],"messages":[{"mine":true,"content":"where?","ts":1700000150}]}""");
        var service = Make(fake);
        Assert.Equal([new Conversation("Fern", "see you", new(2023, 11, 14, 22, 16, 40, DateTimeKind.Utc), true, "https://site.test/photos/9/avatar.jpg")], await service.ConversationsAsync());
        var thread = Assert.Single(await service.ThreadAsync("Fern & co"));
        Assert.Equal((true, "where?"), (thread.Mine, thread.Text));
        Assert.Equal(["/account/messages", "/account/messages/thread?handle=Fern%20%26%20co"], fake.Seen.Select(r => r.RequestUri!.PathAndQuery));
        Assert.Equal("hr_session=abc", fake.Seen[0].Headers.GetValues("Cookie").Single());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"status":"invalid"}""")]
    [InlineData(HttpStatusCode.Unauthorized, """{"status":"signed_out"}""")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedAnswerIsNoMessagesAndNothingIsSent(HttpStatusCode code, string body)
    {
        var service = Make(new Fake(code, body));
        Assert.Empty(await service.ConversationsAsync());
        Assert.Empty(await service.ThreadAsync("Fern"));
        if (code != HttpStatusCode.OK) Assert.False((await service.SendAsync("Fern", "hi")).Ok);
    }

    [Fact]
    public async Task ABlockAndAnIdOfAReceivedMessageComeBackWithTheirConversationAndMessage()
    {
        var service = Make(new Fake(HttpStatusCode.OK, """{"conversations":[{"handle":"Fern","preview":"see you","ts":1700000200,"unread":false,"blocked":true},{"handle":"Doc","key":"@notice","preview":"n","ts":1,"unread":false,"profile":false},{"handle":"Moss","preview":"hello","ts":1700000100,"unread":false}],"messages":[{"mine":false,"content":"hi","ts":1700000150,"id":42},{"mine":true,"content":"where?","ts":1700000140}]}"""));
        Assert.Equal([true, false, false], (await service.ConversationsAsync()).Select(c => c.Blocked));
        Assert.Equal(["Fern", "@notice", "Moss"], (await service.ConversationsAsync()).Select(c => c.Id));
        Assert.Equal([42L, 0L], (await service.ThreadAsync("Fern")).Select(m => m.Id));
    }

    [Fact]
    public async Task AMessageABlockAndAReportAreSentAsPostsOfThePlayersPageWithItsCookie()
    {
        var canned = new Canned(HttpStatusCode.OK, """{"status":"ok"}""");
        var service = new ServerMessagesService(canned.Client(), new ServerCookie { Value = "abc", Host = "site.test" }, NullLogger<ServerMessagesService>.Instance);

        Assert.True((await service.SendAsync("Fern", "hi there & co")).Ok);
        Assert.True((await service.BlockAsync("Fern", true)).Ok);
        Assert.True((await service.BlockAsync("Fern", false)).Ok);
        Assert.True((await service.ReportAsync(42, null)).Ok);
        Assert.True((await service.ReportAsync(43, "abuse")).Ok);

        Assert.Equal([("/account/messages/send", "handle=Fern&text=hi+there+%26+co"), ("/account/messages/block", "handle=Fern&on=1"), ("/account/messages/block", "handle=Fern&on=0"), ("/account/messages/report", "id=42"), ("/account/messages/report", "id=43&reason=abuse")],
            canned.Requests.Select(r => (r.Path, r.Body)));
        Assert.All(canned.Requests, r => Assert.Equal((HttpMethod.Post, "hr_session=abc", true), (r.Method, r.Cookie, r.Marked)));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "no_user", "Msg.NoUser")]
    [InlineData(HttpStatusCode.BadRequest, "self", "Msg.Self")]
    [InlineData(HttpStatusCode.Forbidden, "not_friend", "Msg.NotFriend")]
    [InlineData(HttpStatusCode.BadRequest, "too_long", "Msg.TooLong")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited", "Msg.Rate")]
    [InlineData(HttpStatusCode.BadRequest, "empty", "Msg.Failed")]
    [InlineData(HttpStatusCode.Unauthorized, "signed_out", "Msg.Failed")]
    public async Task AMessageTheServerRefusesFailsWithTheKeyOfItsReason(HttpStatusCode code, string status, string key) =>
        Assert.Equal(Result.Fail(key), await Make(new Fake(code, $$"""{"status":"{{status}}","message":"x","report":null}""")).SendAsync("Fern", "hi"));

    [Fact]
    public async Task ABrokenRefusalIsAFailure() =>
        Assert.Equal(Result.Fail("Msg.Failed"), await Make(new Fake(HttpStatusCode.InternalServerError, "<html>")).SendAsync("Fern", "hi"));

    [Fact]
    public async Task WithoutASessionNothingIsAsked()
    {
        var fake = new Fake(HttpStatusCode.OK, "{}");
        Assert.Empty(await Make(fake, session: null).ConversationsAsync());
        Assert.Empty(fake.Seen);
    }
}
