// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Api;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class TvTests
{
    private static Provider Netflix() => new()
    {
        Key = "netflix",
        MovieUrl = "https://www.netflix.com/title/{id}",
        SeriesUrl = "https://www.netflix.com/title/{id}",
        AndroidTvApp = "com.netflix.ninja",
        AppleTvApp = "com.netflix.Netflix",
    };

    [Fact]
    public void ATitleWithItsOwnIdOpensItsPageWithTheAppAsFallback()
    {
        var movie = new Movie();
        movie.ProviderIds["StreamHubId"] = "20557937";
        Assert.Equal(("https://www.netflix.com/title/20557937", "com.netflix.ninja"), TvController.Target(movie, Netflix(), "android"));
        Assert.Equal(("https://www.netflix.com/title/20557937", "com.netflix.Netflix"), TvController.Target(movie, Netflix(), "apple"));
    }

    [Fact]
    public void WithoutAnIdOrWithLinksOffTheAppAlone()
    {
        Assert.Equal((string.Empty, "com.netflix.ninja"), TvController.Target(new Series(), Netflix(), "android"));
        var movie = new Movie();
        movie.ProviderIds["StreamHubId"] = "1";
        var provider = Netflix();
        provider.TvLinks = false;
        Assert.Equal((string.Empty, "com.netflix.Netflix"), TvController.Target(movie, provider, "apple"));
    }

    [Fact]
    public async Task TheFallbackGetsTheLaunchOnlyWhenTheMainBridgeDoesNotAnswer()
    {
        var asked = new List<string>();
        Task<bool> Answers(bool up, string url)
        {
            asked.Add(url);
            return Task.FromResult(up);
        }

        Assert.Equal("http://pi", await TvController.ChooseBridge("http://pi", "http://local", (u, _) => Answers(true, u), CancellationToken.None));
        Assert.Equal("http://local", await TvController.ChooseBridge("http://pi", "http://local", (u, _) => Answers(false, u), CancellationToken.None));
        Assert.Equal(new[] { "http://pi", "http://pi" }, asked);
        asked.Clear();
        Assert.Equal("http://pi", await TvController.ChooseBridge("http://pi", string.Empty, (u, _) => Answers(false, u), CancellationToken.None));
        Assert.Empty(asked);
    }
}
