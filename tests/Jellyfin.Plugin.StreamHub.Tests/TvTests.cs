// SPDX-License-Identifier: GPL-3.0-or-later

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
}
