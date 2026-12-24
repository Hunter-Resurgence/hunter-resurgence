namespace Resurgence.Server.Tests;

public class TemporaryFailureTests
{
    [Fact]
    public void FailsOnPurposeToShowThatTheRequiredCheckTurnsRed() => Assert.Fail("temporary");
}
