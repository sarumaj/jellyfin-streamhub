// SPDX-License-Identifier: GPL-3.0-or-later

using Jellyfin.Plugin.StreamHub.Injection;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class ScriptInjectionTests
{
    [Theory]
    [InlineData("GET", "/web/", true)]
    [InlineData("GET", "/web/index.html", true)]
    [InlineData("GET", "/jellyfin/web/", true)]
    [InlineData("GET", "/web/main.bundle.js", false)]
    [InlineData("POST", "/web/", false)]
    [InlineData("GET", "/Items", false)]
    public void OnlyTheWebClientsPageIsChanged(string method, string path, bool page)
        => Assert.Equal(page, ScriptInjection.IsPage(method, path));

    [Fact]
    public void TheTagGoesBeforeTheBodyEndsOnce()
    {
        var html = "<html><body><div id=\"reactRoot\"></div></body></html>";
        var once = ScriptInjection.Inject(html, "0.1.0");
        Assert.Equal(
            "<html><body><div id=\"reactRoot\"></div><script src=\"../StreamHub/script.js?v=0.1.0\" defer></script></body></html>",
            once);
        Assert.Equal(once, ScriptInjection.Inject(once, "0.1.0"));
    }

    [Fact]
    public void APageWithoutABodyStaysAsItIs()
        => Assert.Equal("<p>no body</p>", ScriptInjection.Inject("<p>no body</p>", "1"));
}
