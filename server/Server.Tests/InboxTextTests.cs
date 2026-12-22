using System.Text.RegularExpressions;

namespace Resurgence.Server.Tests;

/// <summary>The table of the server's inbox messages (#2156), `inbox-texts.json`.</summary>
public class InboxTextTests
{
    static string Marks(string text) => string.Join(" ", Regex.Matches(text, @"\{[^}]*\}|<[^>]*>|[{}<>]").Select(m => m.Value).Order(StringComparer.Ordinal));

    [Fact]
    public void EveryLanguageHasEveryMessageWithTheSamePlaceholdersAndTags()
    {
        var english = InboxTexts.Table["en"];
        Assert.Equal(MissionTexts.Languages.Append("en").Order(StringComparer.Ordinal), InboxTexts.Table.Keys.Order(StringComparer.Ordinal));
        foreach (var (language, texts) in InboxTexts.Table)
        {
            Assert.Equal(english.Keys.Order(StringComparer.Ordinal), texts.Keys.Order(StringComparer.Ordinal));
            foreach (var (key, text) in texts)
            {
                Assert.True(Marks(english[key]) == Marks(text) && text.Trim() == text && text.Length > 0, $"{language} {key}: {text}");
                Assert.True(language == "en" || key == "bounty_instead" || text != english[key], $"{language} {key} is English");
            }
            // the once-only marker of the big lodge notice is its fixed text
            Assert.False(texts["big_lodge"].StartsWith('{') || texts["big_lodge"].Contains('%') || texts["big_lodge"].Contains('_'), language);
            // the one toast of the table
            Assert.True(MissionTexts.ToastCanDraw(MissionTexts.ToastLetters(texts["challenge_done"])), language);
        }
    }

    [Theory]
    [InlineData("de_DE", "Ihre Namens\u00E4nderung wurde nicht durchgef\u00FChrt.")]
    [InlineData("de", "Ihre Namens\u00E4nderung wurde nicht durchgef\u00FChrt.")]
    [InlineData("en_US", "Your rename was not made.")]
    [InlineData("ja_JP", "Your rename was not made.")]
    [InlineData(null, "Your rename was not made.")]
    public void AMessageIsInTheLanguageElseInEnglish(string? language, string text) =>
        Assert.Equal(text, InboxTexts.Say(language, "rename_refused"));
}
