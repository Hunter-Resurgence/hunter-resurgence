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
                Assert.True(language == "en" || key is "bounty_instead" or "price_refund_item" or "price_refund_next" || text != english[key], $"{language} {key} is English");  // the last two are punctuation
            }
            // the once-only marker of the big lodge notice is its fixed text
            Assert.False(texts["big_lodge"].StartsWith('{') || texts["big_lodge"].Contains('%') || texts["big_lodge"].Contains('_'), language);
            // the one toast of the table
            Assert.True(MissionTexts.ToastCanDraw(MissionTexts.ToastLetters(texts["challenge_done"])), language);
        }
    }

    /// <summary>The prize sentences as approved on #2634: language | place | message. Place 1 pays 400 em$ and a gold trophy, 2 200 em$ and silver, 3 100 em$ and bronze.</summary>
    const string Approved = """
        cs|1|Blahopřejeme: získali jste 1. místo v soutěži „Clarice“. Vaše cena: 400 em$ a zlatá trofej.
        cs|2|Blahopřejeme: získali jste 2. místo v soutěži „Clarice“. Vaše cena: 200 em$ a stříbrná trofej.
        cs|3|Blahopřejeme: získali jste 3. místo v soutěži „Clarice“. Vaše cena: 100 em$ a bronzová trofej.
        da|1|Tillykke: du blev nr. 1 i konkurrencen “Clarice”. Din præmie: 400 em$ og guldtrofæet.
        da|2|Tillykke: du blev nr. 2 i konkurrencen “Clarice”. Din præmie: 200 em$ og sølvtrofæet.
        da|3|Tillykke: du blev nr. 3 i konkurrencen “Clarice”. Din præmie: 100 em$ og bronzetrofæet.
        de|1|Herzlichen Glückwunsch: Sie haben im Wettbewerb „Clarice“ den 1. Platz erreicht. Ihr Preis: 400 em$ und die goldene Trophäe.
        de|2|Herzlichen Glückwunsch: Sie haben im Wettbewerb „Clarice“ den 2. Platz erreicht. Ihr Preis: 200 em$ und die silberne Trophäe.
        de|3|Herzlichen Glückwunsch: Sie haben im Wettbewerb „Clarice“ den 3. Platz erreicht. Ihr Preis: 100 em$ und die bronzene Trophäe.
        en|1|Congratulations: you took 1st place in the competition “Clarice”. Your prize: 400 em$ and the gold trophy.
        en|2|Congratulations: you took 2nd place in the competition “Clarice”. Your prize: 200 em$ and the silver trophy.
        en|3|Congratulations: you took 3rd place in the competition “Clarice”. Your prize: 100 em$ and the bronze trophy.
        es|1|Enhorabuena: has conseguido el 1.er puesto en la competición «Clarice». Tu premio: 400 em$ y el trofeo de oro.
        es|2|Enhorabuena: has conseguido el 2.º puesto en la competición «Clarice». Tu premio: 200 em$ y el trofeo de plata.
        es|3|Enhorabuena: has conseguido el 3.er puesto en la competición «Clarice». Tu premio: 100 em$ y el trofeo de bronce.
        fi|1|Onnittelut: sijoituit 1. sijalle kilpailussa ”Clarice”. Palkintosi: 400 em$ ja kultainen pokaali.
        fi|2|Onnittelut: sijoituit 2. sijalle kilpailussa ”Clarice”. Palkintosi: 200 em$ ja hopeinen pokaali.
        fi|3|Onnittelut: sijoituit 3. sijalle kilpailussa ”Clarice”. Palkintosi: 100 em$ ja pronssinen pokaali.
        fr|1|Félicitations : vous avez obtenu la 1re place dans la compétition « Clarice ». Votre prix : 400 em$ et le trophée d’or.
        fr|2|Félicitations : vous avez obtenu la 2e place dans la compétition « Clarice ». Votre prix : 200 em$ et le trophée d’argent.
        fr|3|Félicitations : vous avez obtenu la 3e place dans la compétition « Clarice ». Votre prix : 100 em$ et le trophée de bronze.
        hu|1|Gratulálunk: 1. helyen végeztél a következő versenyen: „Clarice”. A nyereményed: 400 em$ és az arany trófea.
        hu|2|Gratulálunk: 2. helyen végeztél a következő versenyen: „Clarice”. A nyereményed: 200 em$ és az ezüst trófea.
        hu|3|Gratulálunk: 3. helyen végeztél a következő versenyen: „Clarice”. A nyereményed: 100 em$ és a bronz trófea.
        it|1|Congratulazioni: hai ottenuto il 1º posto nella competizione «Clarice». Il tuo premio: 400 em$ e il trofeo d’oro.
        it|2|Congratulazioni: hai ottenuto il 2º posto nella competizione «Clarice». Il tuo premio: 200 em$ e il trofeo d’argento.
        it|3|Congratulazioni: hai ottenuto il 3º posto nella competizione «Clarice». Il tuo premio: 100 em$ e il trofeo di bronzo.
        nb|1|Gratulerer: du fikk 1. plass i konkurransen «Clarice». Premien din: 400 em$ og gulltrofeet.
        nb|2|Gratulerer: du fikk 2. plass i konkurransen «Clarice». Premien din: 200 em$ og sølvtrofeet.
        nb|3|Gratulerer: du fikk 3. plass i konkurransen «Clarice». Premien din: 100 em$ og bronsetrofeet.
        nl|1|Gefeliciteerd: je hebt de 1e plaats behaald in de wedstrijd “Clarice”. Je prijs: 400 em$ en de gouden trofee.
        nl|2|Gefeliciteerd: je hebt de 2e plaats behaald in de wedstrijd “Clarice”. Je prijs: 200 em$ en de zilveren trofee.
        nl|3|Gefeliciteerd: je hebt de 3e plaats behaald in de wedstrijd “Clarice”. Je prijs: 100 em$ en de bronzen trofee.
        pl|1|Gratulacje: zajmujesz 1. miejsce w konkursie „Clarice”. Twoja nagroda: 400 em$ i złote trofeum.
        pl|2|Gratulacje: zajmujesz 2. miejsce w konkursie „Clarice”. Twoja nagroda: 200 em$ i srebrne trofeum.
        pl|3|Gratulacje: zajmujesz 3. miejsce w konkursie „Clarice”. Twoja nagroda: 100 em$ i brązowe trofeum.
        pt-BR|1|Parabéns: você ficou em 1º lugar na competição “Clarice”. Seu prêmio: 400 em$ e o troféu de ouro.
        pt-BR|2|Parabéns: você ficou em 2º lugar na competição “Clarice”. Seu prêmio: 200 em$ e o troféu de prata.
        pt-BR|3|Parabéns: você ficou em 3º lugar na competição “Clarice”. Seu prêmio: 100 em$ e o troféu de bronze.
        pt-PT|1|Parabéns: ficou em 1.º lugar na competição «Clarice». O seu prémio: 400 em$ e o troféu de ouro.
        pt-PT|2|Parabéns: ficou em 2.º lugar na competição «Clarice». O seu prémio: 200 em$ e o troféu de prata.
        pt-PT|3|Parabéns: ficou em 3.º lugar na competição «Clarice». O seu prémio: 100 em$ e o troféu de bronze.
        ro|1|Felicitări: ați obținut locul 1 în competiția „Clarice”. Premiul dvs.: 400 em$ și trofeul de aur.
        ro|2|Felicitări: ați obținut locul 2 în competiția „Clarice”. Premiul dvs.: 200 em$ și trofeul de argint.
        ro|3|Felicitări: ați obținut locul 3 în competiția „Clarice”. Premiul dvs.: 100 em$ și trofeul de bronz.
        ru|1|Поздравляем: вы заняли 1-е место в соревновании «Clarice». Ваш приз: 400 em$ и золотой трофей.
        ru|2|Поздравляем: вы заняли 2-е место в соревновании «Clarice». Ваш приз: 200 em$ и серебряный трофей.
        ru|3|Поздравляем: вы заняли 3-е место в соревновании «Clarice». Ваш приз: 100 em$ и бронзовый трофей.
        sl|1|Čestitamo: tvoja uvrstitev na tekmovanju »Clarice« je 1. mesto. Tvoja nagrada: 400 em$ in zlata trofeja.
        sl|2|Čestitamo: tvoja uvrstitev na tekmovanju »Clarice« je 2. mesto. Tvoja nagrada: 200 em$ in srebrna trofeja.
        sl|3|Čestitamo: tvoja uvrstitev na tekmovanju »Clarice« je 3. mesto. Tvoja nagrada: 100 em$ in bronasta trofeja.
        sv|1|Grattis: du tog förstaplatsen i tävlingen ”Clarice”. Ditt pris: 400 em$ och guldtrofén.
        sv|2|Grattis: du tog andraplatsen i tävlingen ”Clarice”. Ditt pris: 200 em$ och silvertrofén.
        sv|3|Grattis: du tog tredjeplatsen i tävlingen ”Clarice”. Ditt pris: 100 em$ och bronstrofén.
        tr|1|Tebrikler: “Clarice” yarışmasında 1. oldunuz. Ödülünüz: 400 em$ ve altın kupa.
        tr|2|Tebrikler: “Clarice” yarışmasında 2. oldunuz. Ödülünüz: 200 em$ ve gümüş kupa.
        tr|3|Tebrikler: “Clarice” yarışmasında 3. oldunuz. Ödülünüz: 100 em$ ve bronz kupa.
        """;

    [Fact]
    public void TheCompetitionPrizeMessageReadsAsApprovedInEveryLanguageAndPlace()
    {
        var rows = Approved.Split('\n', StringSplitOptions.TrimEntries).Select(r => r.Split('|')).ToList();
        Assert.Equal(57, rows.Count);
        foreach (var row in rows)
        {
            var place = int.Parse(row[1], System.Globalization.CultureInfo.InvariantCulture);
            var (em, medal) = place switch { 1 => (400, "gold"), 2 => (200, "silver"), _ => (100, "bronze") };
            Assert.Equal(row[2], InboxTexts.Prize(row[0], place, "Clarice", em, 0, $"christmas_2026_comp_{medal}"));
        }
    }

    [Fact]
    public void ATrophyWithoutAMedalIsNamedOnlyAsATrophy() =>
        Assert.Equal("Congratulations: you took 1st place in the competition “Cup”. Your prize: 400 em$, 50 gm$ and a trophy.", InboxTexts.Prize(null, 1, "Cup", 400, 50, "test_cup"));

    [Theory]
    [InlineData("de_DE", "Ihre Namens\u00E4nderung wurde nicht durchgef\u00FChrt.")]
    [InlineData("de", "Ihre Namens\u00E4nderung wurde nicht durchgef\u00FChrt.")]
    [InlineData("en_US", "Your rename was not made.")]
    [InlineData("ja_JP", "Your rename was not made.")]
    [InlineData(null, "Your rename was not made.")]
    public void AMessageIsInTheLanguageElseInEnglish(string? language, string text) =>
        Assert.Equal(text, InboxTexts.Say(language, "rename_refused"));
}
