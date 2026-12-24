using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>Which changed rules let `serve` listen before it fills a table again (docs/server.md#per-player-aggregates): only those whose old rows are a complete board for everything the new rule shows.</summary>
public class RefillAfterStartTests
{
    const string Season = "campaign-1;season;100;200;5;45,79;[1];[1]";

    [Theory]
    [InlineData(Season, "campaign-1;season;100;300;5;45;[1,2];[1]", true)]  // a later end, fewer coats, other ammunition
    [InlineData(Season, "campaign-1;other;100;200;5;45,79;[1];[1]", false)]  // another event has no rows yet
    [InlineData(Season, "campaign-1;season;150;200;5;45,79;[1];[1]", false)]  // the same name a year later
    [InlineData(Season, "campaign-1;season;100;200;6;45,79;[1];[1]", false)]  // another animal
    [InlineData(Season, "campaign-2;season;100;200;5;45,79;[1];[1]", false)]  // other counting code
    [InlineData("no campaign", Season, false)]
    public void EventCounts(string was, string now, bool stands) => Assert.Equal(stands, EventCountsTable.Instance.StandsIn(was, now));

    [Theory]
    [InlineData("candidates-1;18:1:2;49:3:4", "candidates-1;18:1.5:2;49:3:4", true)]
    [InlineData("candidates-1;18:1:2", "candidates-1;18:1:2;49:3:4", false)]  // a new non-typical board would be empty
    [InlineData("candidates-1;18:1:2", "candidates-2;18:1:2", false)]
    public void Bests(string was, string now, bool stands) => Assert.Equal(stands, BestsTable.Instance.StandsIn(was, now));

    const string Two = "competitions-1;1;0;9;{\"species\":18};50;|2;0;9;{\"species\":8};any;";

    [Theory]
    [InlineData(Two, "competitions-1;1;0;9;{\"species\":18};50,51;|2;0;9;{\"species\":8};any;", true)]  // the catalogue gave a rule another weapon
    [InlineData(Two, "competitions-1;2;0;9;{\"species\":8};any;", true)]  // one is gone
    [InlineData(Two, "competitions-1;", true)]
    [InlineData(Two, "competitions-1;3;0;9;{\"species\":18};50;", false)]  // a new one has no rows
    [InlineData(Two, "competitions-1;1;0;9;{\"species\":8};50;", false)]  // another rule
    [InlineData(Two, "competitions-1;1;0;12;{\"species\":18};50;", false)]  // another end
    [InlineData(Two, "competitions-2;1;0;9;{\"species\":18};50;", false)]
    public void Competitions(string was, string now, bool stands) => Assert.Equal(stands, CompetitionEntriesTable.Instance.StandsIn(was, now));
}
