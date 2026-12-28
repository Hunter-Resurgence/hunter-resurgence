using System.Diagnostics;

namespace Resurgence.Tests.WebTests;

/// <summary>Where CSS anchor positioning is missing, shell.js places a row menu by hand. No browser here does without it, so the script runs under Node with a stand-in menu and button.</summary>
public sealed class RowMenuScriptTests
{
    const string Harness = """
        const on = {}, out = {};
        let open = false;
        const menu = { id: 'm', offsetWidth: 160, offsetHeight: 66, style: {}, matches: () => true, hidePopover: () => { open = false; out.closed = (out.closed ?? 0) + 1; } };
        let at = { top: 100, bottom: 130, right: 650 };
        globalThis.window = { scrollTo: () => { }, scrollY: 0 };
        globalThis.history = { pushState: () => { }, replaceState: () => { } };
        globalThis.location = { href: 'http://x/' };
        globalThis.ResizeObserver = class { observe() { } };
        globalThis.CSS = { supports: () => process.argv[3] === 'anchors' };
        globalThis.innerHeight = 560;
        globalThis.addEventListener = (type, f) => on[type] = f;
        globalThis.document = { addEventListener: (type, f) => on[type] = f, querySelector: () => ({ getBoundingClientRect: () => at }), querySelectorAll: () => open ? [menu] : [] };
        await import(process.argv[2]);
        out.listens = ['resize', 'scroll', 'toggle'].filter(k => on[k]).join();
        if (on.toggle) {
            const show = () => { open = true; on.toggle({ target: menu, newState: 'open' }); return menu.style.left + ' ' + menu.style.top; };
            out.below = show();
            on.scroll({ target: menu });
            out.ownScroll = open;
            on.scroll({ target: {} });
            out.listScroll = open;
            at = { top: 500, bottom: 530, right: 650 };
            out.above = show();
            on.resize({ target: {} });
            out.resized = open;
        }
        console.log(JSON.stringify(out));
        """;

    static string Run(string world)
    {
        var script = Path.Combine(Path.GetTempPath(), $"rowmenu-{Guid.NewGuid():N}.mjs");
        File.WriteAllText(script, Harness);
        try
        {
            var shell = new Uri(Repo.Path("src", "Ui", "wwwroot", "shell.js")).AbsoluteUri;
            using var node = Process.Start(new ProcessStartInfo("node", [script, shell, world]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var output = node.StandardOutput.ReadToEndAsync();
            var errors = node.StandardError.ReadToEnd();
            node.WaitForExit();
            Assert.True(node.ExitCode == 0, errors);
            return output.GetAwaiter().GetResult().Trim();
        }
        finally { File.Delete(script); }
    }

    [Fact]
    public void WithoutAnchorPositioningTheMenuOpensAtItsButtonAndClosesRatherThanStayBehind() =>
        Assert.Equal("""{"listens":"resize,scroll,toggle","below":"490px 134px","ownScroll":true,"closed":2,"listScroll":false,"above":"490px 430px","resized":false}""", Run(""));

    [Fact]
    public void WithAnchorPositioningTheScriptStaysOut() => Assert.Equal("""{"listens":""}""", Run("anchors"));
}
