using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.Localization;
using Resurgence.Server;
using Resurgence.Services;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The server-drawn card (#1962) says what the viewer's card says (#1961): the two line builders, run on one kill's sheet, give the same keys, labels and values in every language and unit.</summary>
public class ShareCardLinesTests : StateTestBase
{
    /// <summary>The website's texts of one language as a localizer: the language's resx over the English one, as the resource lookup falls back.</summary>
    sealed class Resx(Dictionary<string, string> texts) : IStringLocalizer
    {
        public LocalizedString this[string name] => texts.TryGetValue(name, out var v) ? new(name, v) : new(name, name, resourceNotFound: true);

        public LocalizedString this[string name, params object[] arguments] => this[name];

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => texts.Select(t => new LocalizedString(t.Key, t.Value));
    }

    [Fact]
    public void BothBuildersGiveTheSameLinesInEveryLanguageAndUnit()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "hunter-resurgence.slnx"))) root = Path.GetDirectoryName(root)!;
        Dictionary<string, string> Load(string lang) => XDocument.Load(Path.Combine(root, "src", "Ui", lang == "en" ? "Strings.resx" : $"Strings.{lang}.resx")).Descendants("data").ToDictionary(d => (string)d.Attribute("name")!, d => (string)d.Element("value")!);
        var english = Load("en");

        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.NoteLaunch(ME, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        var sheet = (JsonObject)JsonNode.Parse("""
            {"species": "Alpine Ibex", "gender": "female", "hasScore": true, "score": 123.45678, "weapon": "Test Rifle", "ammo": "Test Bullet", "distanceM": 82.549, "weightKg": 64.35,
             "shotLocation": "Test Reserve (-9000, 5000)", "when": 1700000500,
             "shotRows": [{"organKeys": ["animal_organ_heart", "animal_organ_rightlung"]}, {"organKeys": ["animal_organ_heart", "animal_body_part_neck"]}]}
            """)!;
        var scoreSheet = new ScoreSheet("score", "Alpine Ibex", [], [], [], [], "Test Rifle", false, "Test Bullet", 82.549, "", "", "", "", 64.35, "", 0, 0, "Test Reserve (-9000, 5000)", 0,
            DateTimeOffset.FromUnixTimeSeconds(1700000500).UtcDateTime, 0, 123.45678, null, Gender: "female",
            ShotRows: [new SheetShot(1, "", "", "", 0, "", "", "", "", OrganKeys: ["animal_organ_heart", "animal_organ_rightlung"]), new SheetShot(2, "", "", "", 0, "", "", "", "", OrganKeys: ["animal_organ_heart", "animal_body_part_neck"])]);

        foreach (var lang in CardTexts.Table.Keys)
        {
            var localizer = new Resx(lang == "en" ? english : english.Concat(Load(lang)).ToLookup(e => e.Key, e => e.Value).ToDictionary(g => g.Key, g => g.Last()));
            foreach (var (imperial, position) in new[] { (false, false), (true, false), (false, true) })
            {
                state.Store.SetUsesImperial(ME, imperial);
                state.Store.SetDateFormat(ME, "dd/MM/yyyy");
                var viewer = Resurgence.Services.HarvestCardSettings.Default with { Fields = [.. Resurgence.Services.HarvestCardSettings.FieldKeys], ReservePosition = position };
                var server = HarvestCardSettings.Default with { Fields = [.. HarvestCardSettings.FieldKeys], ReservePosition = position };
                Assert.Equal(Resurgence.Ui.HarvestCardLines.Lines(localizer, scoreSheet, state.Store.HandleOf(ME)!, viewer, imperial, null, "dd/MM/yyyy").Select(l => (l.Key, l.Label, l.Value)),
                             state.CardLines(sheet, state.CardInputsOf(ME) with { Settings = server }, lang).Select(l => (l.Key, l.Label, l.Value)));
            }
        }
    }
}
