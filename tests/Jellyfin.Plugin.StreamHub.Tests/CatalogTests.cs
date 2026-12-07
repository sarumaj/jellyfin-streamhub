// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Catalog;
using Jellyfin.Plugin.StreamHub.Configuration;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

/// <summary>
/// TMDB and Wikidata in one stand-in, answering as their APIs do (discover, details, watch
/// providers, seasons; SPARQL results), and recording the calls.
/// </summary>
internal sealed class Stand : HttpMessageHandler
{
    public List<string> Calls { get; } = new();

    // (kind, TMDB provider id) -> the titles discover lists, the most popular first.
    public Dictionary<(string Kind, int Provider), List<object>> Discover { get; } = new();

    // (kind, TMDB id) -> offers by kind ("flatrate": [ids]) in DE.
    public Dictionary<(string Kind, int Id), Dictionary<string, int[]>> Offers { get; } = new();

    // (kind, TMDB id, region) -> offers by kind ("free": [ids]) in an explicit region.
    public Dictionary<(string Kind, int Id, string Region), Dictionary<string, int[]>> RegionalOffers { get; } = new();

    // TMDB id of a series -> its seasons: season -> episodes' air dates.
    public Dictionary<int, Dictionary<int, string[]>> Seasons { get; } = new();

    // TMDB id -> the provider's own id on Wikidata.
    public Dictionary<int, string> Wikidata { get; } = new();

    public int TooMany { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Calls.Add(uri.AbsolutePath + uri.Query);
        if (TooMany > 0)
        {
            TooMany--;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        }

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        // TMDB's paths below its version (/3/).
        var parts = uri.AbsolutePath.Trim('/').Split('/').SkipWhile(p => p == "3").ToArray();
        object body;
        if (uri.Host == "query.wikidata.example")
        {
            var sparql = query["query"]!;
            var ids = Wikidata.Where(w => sparql.Contains($"\"{w.Key}\"", StringComparison.Ordinal));
            var property = sparql.Contains("P1874", StringComparison.Ordinal) ? "P1874" : "P7595";
            body = new
            {
                results = new
                {
                    bindings = ids.Select(w => new Dictionary<string, object>
                    {
                        ["tmdb"] = new { value = w.Key.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                        [property] = new { value = w.Value },
                    }),
                },
            };
        }
        else if (parts[0] == "discover")
        {
            var kind = parts[1];
            var providers = query["with_watch_providers"]!.Split('|').Select(int.Parse);
            var results = providers.SelectMany(p => Discover.GetValueOrDefault((kind, p)) ?? new List<object>()).ToList();
            body = new { results, total_pages = 1 };
        }
        else if (parts.Length == 4 && parts[2] == "watch")
        {
            var kind = parts[0];
            var id = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            var results = new Dictionary<string, object>();
            if (Offers.TryGetValue((kind, id), out var deOffers))
            {
                results["DE"] = deOffers.ToDictionary(o => o.Key, o => o.Value.Select(i => new { provider_id = i }));
            }

            foreach (var ((rKind, rId, region), offers) in RegionalOffers.Where(e => e.Key.Kind == kind && e.Key.Id == id))
            {
                results[region] = offers.ToDictionary(o => o.Key, o => o.Value.Select(i => new { provider_id = i }));
            }

            body = new { results };
        }
        else if (parts.Length == 4 && parts[2] == "season")
        {
            var id = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            var number = int.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture);
            body = new { episodes = Seasons[id][number].Select((date, i) => new { episode_number = i + 1, air_date = date }) };
        }
        else if (parts[0] == "tv")
        {
            var id = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            var seasons = Seasons.GetValueOrDefault(id) ?? new Dictionary<int, string[]>();
            var last = seasons.Count > 0 ? seasons.Keys.Max() : 0;
            body = new
            {
                id,
                name = "Series " + id,
                first_air_date = "2020-01-01",
                seasons = seasons.Select(s => new { season_number = s.Key, episode_count = s.Value.Length }),
                last_episode_to_air = new { season_number = last, episode_number = seasons.GetValueOrDefault(last)?.Length ?? 0, air_date = "x" },
            };
        }
        else
        {
            var id = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            body = new { id, title = "Film " + id, release_date = "2021-05-05" };
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        });
    }
}

public sealed class CatalogTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 3);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "streamhub-" + Guid.NewGuid().ToString("N"));
    private readonly Stand _stand = new();

    public CatalogTests() => Http.Backoff = _ => TimeSpan.Zero;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }

        _stand.Dispose();
    }

    private static PluginConfiguration Config()
    {
        var config = new PluginConfiguration { Region = "DE", PopularMovies = 10, PopularSeries = 10, GraceDays = 14 };
        var netflix = new Provider
        {
            Key = "netflix",
            Name = "Netflix",
            WikidataMovie = "P1874",
            WikidataSeries = "P1874",
            MovieUrl = "https://www.netflix.com/title/{id}",
            SearchUrl = "https://www.netflix.com/search?q={title}",
        };
        netflix.TmdbIds.Add(8);
        var disney = new Provider { Key = "disney_plus", Name = "Disney+", SearchUrl = "x{title}" };
        disney.TmdbIds.Add(337);
        config.Providers.Add(netflix);
        config.Providers.Add(disney);
        return config;
    }

    private CatalogSync Sync(PluginConfiguration config, DateOnly? today = null)
    {
        var client = new HttpClient(_stand);
        return new CatalogSync(
            new TmdbClient(client, "key", new Uri("https://api.tmdb.example/3/")),
            new WikidataClient(client, new Uri("https://query.wikidata.example/sparql")),
            config,
            _root,
            today ?? Today);
    }

    private static object Film(int id) => new { id, title = "Film " + id, release_date = "2021-05-05" };

    private string[] Files() => Directory.Exists(_root)
        ? Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/')).Order().ToArray()
        : Array.Empty<string>();

    [Fact]
    public async Task EachProvidersTitlesBecomePlaceholdersAndTheFirstProviderWins()
    {
        _stand.Discover[("movie", 8)] = new List<object> { Film(1), Film(2) };
        _stand.Discover[("movie", 337)] = new List<object> { Film(2), Film(3) };
        _stand.Wikidata[1] = "80100172";
        var state = new CatalogState();
        var report = await Sync(Config()).RunAsync(state, CancellationToken.None);
        Assert.Equal(3, report.Titles);
        Assert.Equal(
            new[] { "movies/Film 1 (2021) [tmdbid-1]/Film 1 (2021) [tmdbid-1].strm", "movies/Film 2 (2021) [tmdbid-2]/Film 2 (2021) [tmdbid-2].strm", "movies/Film 3 (2021) [tmdbid-3]/Film 3 (2021) [tmdbid-3].strm" },
            Files());
        Assert.Equal("netflix", state.Titles["movie:2"].Provider);
        Assert.Equal("disney_plus", state.Titles["movie:3"].Provider);
        Assert.Equal("80100172", state.Titles["movie:1"].ProviderId);
        Assert.Equal(CatalogFiles.Handoff + "movie/1\n", File.ReadAllText(Path.Combine(_root, "movies/Film 1 (2021) [tmdbid-1]/Film 1 (2021) [tmdbid-1].strm")));
    }

    [Fact]
    public async Task ASeriesHasAFileForEveryAiredEpisodeOnly()
    {
        _stand.Discover[("tv", 8)] = new List<object> { new { id = 7, name = "Dark", first_air_date = "2017-12-01" } };
        _stand.Seasons[7] = new Dictionary<int, string[]> { [1] = new[] { "2017-12-01", "2017-12-01" }, [2] = new[] { "2026-11-30", "2027-01-01" } };
        await Sync(Config()).RunAsync(new CatalogState(), CancellationToken.None);
        Assert.Equal(
            new[] { "shows/Dark (2017) [tmdbid-7]/Season 01/Dark (2017) S01E01.strm", "shows/Dark (2017) [tmdbid-7]/Season 01/Dark (2017) S01E02.strm", "shows/Dark (2017) [tmdbid-7]/Season 02/Dark (2017) S02E01.strm" },
            Files());
    }

    [Fact]
    public async Task WikidataIsAskedAgainOnlyAfterThirtyDays()
    {
        _stand.Discover[("movie", 8)] = new List<object> { Film(1) };
        var state = new CatalogState();
        await Sync(Config()).RunAsync(state, CancellationToken.None);
        await Sync(Config(), Today.AddDays(10)).RunAsync(state, CancellationToken.None);
        Assert.Single(_stand.Calls, c => c.Contains("sparql", StringComparison.Ordinal));
        await Sync(Config(), Today.AddDays(31)).RunAsync(state, CancellationToken.None);
        Assert.Equal(2, _stand.Calls.Count(c => c.Contains("sparql", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ANamedTitleCountsOnlyWhenAProviderOffersItSo()
    {
        var config = Config();
        config.Titles.AddRange(new[] { "movie:50", "movie:51", "nonsense" });
        _stand.Offers[("movie", 50)] = new Dictionary<string, int[]> { ["flatrate"] = new[] { 337 } };
        _stand.Offers[("movie", 51)] = new Dictionary<string, int[]> { ["rent"] = new[] { 8 } };
        var state = new CatalogState();
        var report = await Sync(config).RunAsync(state, CancellationToken.None);
        Assert.Equal("disney_plus", state.Titles["movie:50"].Provider);
        Assert.False(state.Titles.ContainsKey("movie:51"));
        Assert.Contains(report.Messages, m => m.StartsWith("movie:51: on none", StringComparison.Ordinal));
        Assert.Contains(report.Messages, m => m.StartsWith("nonsense:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATitleNoProviderOffersIsMarkedThenRemovedAfterTheGraceDays()
    {
        _stand.Discover[("movie", 8)] = new List<object> { Film(1) };
        var state = new CatalogState();
        await Sync(Config()).RunAsync(state, CancellationToken.None);
        _stand.Discover[("movie", 8)] = new List<object>();
        var report = await Sync(Config(), Today.AddDays(1)).RunAsync(state, CancellationToken.None);
        Assert.Equal(1, report.Ended);
        Assert.Equal(Today.AddDays(1), state.Titles["movie:1"].Ended);
        Assert.NotEmpty(Files());
        report = await Sync(Config(), Today.AddDays(15)).RunAsync(state, CancellationToken.None);
        Assert.Equal(1, report.Removed);
        Assert.Empty(state.Titles);
        Assert.DoesNotContain(Files(), f => f.EndsWith(".strm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARenamedTitlesOldFolderGoes()
    {
        _stand.Discover[("movie", 8)] = new List<object> { new { id = 1, title = "Old name", release_date = "2021-01-01" } };
        var state = new CatalogState();
        await Sync(Config()).RunAsync(state, CancellationToken.None);
        _stand.Discover[("movie", 8)] = new List<object> { new { id = 1, title = "New name", release_date = "2021-01-01" } };
        await Sync(Config()).RunAsync(state, CancellationToken.None);
        Assert.Equal(new[] { "movies/New name (2021) [tmdbid-1]/New name (2021) [tmdbid-1].strm" }, Files());
    }

    [Fact]
    public async Task TooManyRequestsAreTriedAgain()
    {
        _stand.Discover[("movie", 8)] = new List<object> { Film(1) };
        _stand.TooMany = 2;
        var report = await Sync(Config()).RunAsync(new CatalogState(), CancellationToken.None);
        Assert.Equal(1, report.Titles);
    }

    [Fact]
    public void TheApiKeyStaysOutOfMessages()
        => Assert.Equal("https://x/3/movie/1?api_key=***&page=2", Http.Redact("https://x/3/movie/1?api_key=secret&page=2"));

    [Theory]
    [InlineData("/c/movies/Up (2009) [tmdbid-14160]/Up (2009) [tmdbid-14160].strm", "movie:14160")]
    [InlineData("/c/shows/Dark (2017) [tmdbid-70523]/Season 01/Dark S01E01.strm", "tv:70523")]
    [InlineData("/c/shows/Dark (2017) [tmdbid-70523]", "tv:70523")]
    [InlineData("/other/movies/Up [tmdbid-1]/Up.strm", null)]
    [InlineData("/c/music/Up [tmdbid-1]/a.mp3", null)]
    public void APlaceholdersPathGivesItsTitle(string path, string? key) => Assert.Equal(key, CatalogFiles.KeyOfPath(path, "/c"));

    [Fact]
    public void AnItemKeepsItsOwnTagsAndIdsBesidesTheCatalogs()
    {
        var entry = new TitleState { Provider = "netflix", ProviderId = "80100172", Ended = Today };
        var (tags, ids) = CatalogLibrary.Wanted(
            new[] { "favourite", "streamhub", "provider:disney_plus" },
            new Dictionary<string, string> { ["Tmdb"] = "1", ["StreamHub"] = "disney_plus" },
            entry);
        Assert.Equal(new[] { "favourite", "streamhub", "provider:netflix", "streamhub:ended" }, tags);
        Assert.Equal("1", ids["Tmdb"]);
        Assert.Equal("netflix", ids["StreamHub"]);
        Assert.Equal("80100172", ids["StreamHubId"]);
    }

    [Fact]
    public async Task AProviderCanOverrideTheCatalogRegion()
    {
        var config = Config();
        var artePl = new Provider
        {
            Key = "arte_pl",
            Name = "ARTE PL",
            Region = "pl",
            SearchUrl = "https://www.arte.tv/pl/search/?q={title}",
        };
        artePl.TmdbIds.Add(234);
        artePl.Monetization.Add("free");
        config.Providers.Add(artePl);
        config.Titles.AddRange(new[] { "movie:60", "movie:61" });

        _stand.Discover[("movie", 234)] = new List<object> { Film(10) };
        _stand.RegionalOffers[("movie", 60, "PL")] = new Dictionary<string, int[]> { ["free"] = new[] { 234 } };
        // Offered on Netflix only in PL, not DE: Netflix is DE-only so movie:61 must not match.
        _stand.RegionalOffers[("movie", 61, "PL")] = new Dictionary<string, int[]> { ["flatrate"] = new[] { 8 } };

        var state = new CatalogState();
        var report = await Sync(config).RunAsync(state, CancellationToken.None);

        Assert.Contains(_stand.Calls, c => c.Contains("with_watch_providers=234", StringComparison.Ordinal) && c.Contains("watch_region=PL", StringComparison.Ordinal));
        Assert.Contains(_stand.Calls, c => c.Contains("with_watch_providers=8", StringComparison.Ordinal) && c.Contains("watch_region=DE", StringComparison.Ordinal));
        Assert.Equal("arte_pl", state.Titles["movie:10"].Provider);
        Assert.Equal("arte_pl", state.Titles["movie:60"].Provider);
        Assert.False(state.Titles.ContainsKey("movie:61"));
        Assert.Contains(report.Messages, m => m.StartsWith("movie:61: on none of the providers in DE, PL", StringComparison.Ordinal));
    }
}
