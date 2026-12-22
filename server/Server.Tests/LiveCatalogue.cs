using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>The real catalogue as the live server loads it (<see cref="Replay.LoadState"/>: the install's connect lists and item definitions), from MISSION_CATALOGUE, MISSION_RULES (optional) and MISSION_INSTALL, the game's folder.</summary>
static class LiveCatalogue
{
    public const string Missing = "the live catalogue needs MISSION_CATALOGUE (the catalogue's application JSON), MISSION_INSTALL (the game's folder) and, for the operator's rules, MISSION_RULES: docs/mission-cases.md";

    /// <summary>The state and the catalogue's JSON; null without the settings. <paramref name="dir"/> gets the data files and the database.</summary>
    public static (State State, JsonObject App)? Load(string dir)
    {
        static string? Env(string name) => Environment.GetEnvironmentVariable(name);
        var (catalogue, rules, install) = (Env("MISSION_CATALOGUE"), Env("MISSION_RULES"), Env("MISSION_INSTALL"));
        if (!File.Exists(catalogue) || !Directory.Exists(install))
            return null;
        File.Copy(catalogue, Path.Combine(dir, "catalogue.json"), true);
        if (!string.IsNullOrEmpty(rules))
            File.Copy(rules, Path.Combine(dir, State.MissionRulesFile), true);
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))))
        {
            ["install_dir"] = install, ["data_dir"] = dir, ["offline_mode"] = false,
        };
        return (Replay.LoadState(cfg, dir)!, JsonNode.Parse(File.ReadAllText(catalogue))!.AsObject());
    }
}
