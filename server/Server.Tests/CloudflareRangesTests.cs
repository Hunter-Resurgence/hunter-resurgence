using System.Net;
using System.Text.RegularExpressions;

namespace Resurgence.Server.Tests;

/// <summary>The Cloudflare ranges live in two hand-kept copies, Caddy's `trusted_proxies` and `IpRange.CloudflareEdge` (docs/deploy.md, "Firewall"): they must stay the same list.</summary>
public class CloudflareRangesTests
{
    [Fact]
    public void TheCaddyfileTrustsTheRangesTheServerNeverBans()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "deploy", "Caddyfile"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var caddy = Regex.Match(File.ReadAllText(Path.Combine(dir.FullName, "deploy", "Caddyfile")), @"^\s*trusted_proxies static (.+)$", RegexOptions.Multiline);
        Assert.True(caddy.Success);
        Assert.Equal(
            IpRange.CloudflareEdge.Select(n => n.ToString()).Order(StringComparer.Ordinal),
            caddy.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(r => IPNetwork.Parse(r).ToString()).Order(StringComparer.Ordinal));
    }
}
