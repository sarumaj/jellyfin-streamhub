// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;

// The presets are made once, at the first start: constant arrays are fine there.
#pragma warning disable CA1861

namespace Jellyfin.Plugin.StreamHub.Configuration;

/// <summary>
/// The providers a new installation starts with: the big international subscriptions, whose
/// TMDB ids are the same in every region (TMDB's discover page lists a region's). The settings
/// page edits, removes and adds them; a provider without a title link opens its search.
/// </summary>
public static class ProviderPresets
{
    /// <summary>The presets, in order of preference.</summary>
    /// <returns>New provider settings.</returns>
    public static IEnumerable<Provider> Defaults()
    {
        yield return Make("netflix", "Netflix", new[] { 8, 1796 }, "https://www.netflix.com/search?q={title}",
            movie: "https://www.netflix.com/title/{id}", series: "https://www.netflix.com/title/{id}",
            wikidataMovie: "P1874", wikidataSeries: "P1874", android: "com.netflix.ninja", apple: "com.netflix.Netflix");
        yield return Make("disney_plus", "Disney+", new[] { 337 }, "https://www.disneyplus.com/search?q={title}",
            movie: "https://www.disneyplus.com/movies/wd/{id}", series: "https://www.disneyplus.com/series/wp/{id}",
            wikidataMovie: "P7595", wikidataSeries: "P7596", android: "com.disney.disneyplus", apple: "com.disney.disneyplus");
        yield return Make("prime_video", "Prime Video", new[] { 9, 2100 }, "https://www.primevideo.com/search?phrase={title}",
            android: "com.amazon.amazonvideo.livingroom", apple: "com.amazon.aiv.AIVApp");
        yield return Make("apple_tv", "Apple TV", new[] { 350 }, "https://tv.apple.com/search?term={title}",
            movie: "https://tv.apple.com/movie/{id}", series: "https://tv.apple.com/show/{id}",
            wikidataMovie: "P9586", wikidataSeries: "P9751", android: "com.apple.atve.androidtv.appletv", apple: "com.apple.TVWatchList");
        yield return Make("paramount_plus", "Paramount+", new[] { 531 }, "https://www.paramountplus.com/search/?q={title}",
            android: "com.cbs.ott");
    }

    private static Provider Make(
        string key,
        string name,
        int[] tmdbIds,
        string search,
        string movie = "",
        string series = "",
        string wikidataMovie = "",
        string wikidataSeries = "",
        string android = "",
        string apple = "")
    {
        var provider = new Provider
        {
            Key = key,
            Name = name,
            SearchUrl = search,
            MovieUrl = movie,
            SeriesUrl = series,
            WikidataMovie = wikidataMovie,
            WikidataSeries = wikidataSeries,
            AndroidTvApp = android,
            AppleTvApp = apple,
        };
        provider.TmdbIds.AddRange(tmdbIds);
        return provider;
    }
}
