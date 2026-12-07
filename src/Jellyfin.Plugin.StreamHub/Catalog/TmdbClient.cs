// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>TMDB's API, with a v3 key (api_key) or a v4 read access token (Bearer).</summary>
public class TmdbClient
{
    /// <summary>TMDB's API.</summary>
    public static readonly Uri DefaultApi = new("https://api.themoviedb.org/3/");

    // A title's name and date: a film's, else a series' (discover and details alike).
    private static readonly string[] NameFields = { "title", "name", "original_title", "original_name" };
    private static readonly string[] DateFields = { "release_date", "first_air_date" };

    private readonly HttpClient _client;
    private readonly string _key;
    private readonly Uri _api;

    /// <summary>Initializes a new instance of the <see cref="TmdbClient"/> class.</summary>
    /// <param name="client">The HTTP client.</param>
    /// <param name="key">The key or token.</param>
    /// <param name="api">The API's address (tests: a stand-in).</param>
    public TmdbClient(HttpClient client, string key, Uri? api = null)
    {
        _client = client;
        _key = key;
        _api = api ?? DefaultApi;
    }

    private bool Bearer => _key.Length > 40;

    /// <summary>A GET of the API.</summary>
    /// <param name="path">The path below the API, without its slash.</param>
    /// <param name="query">The parameters.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The answer.</returns>
    public Task<JsonDocument> GetAsync(string path, IDictionary<string, string> query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new Dictionary<string, string>(query);
        if (!Bearer)
        {
            parameters["api_key"] = _key;
        }

        var text = string.Join('&', parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        var url = new Uri(_api, path + (text.Length > 0 ? "?" + text : string.Empty));
        return Http.GetJsonAsync(
            _client,
            url,
            request =>
            {
                if (Bearer)
                {
                    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _key);
                }
            },
            cancellationToken);
    }

    /// <summary>The provider's most popular titles of a kind in the region, with its kinds of offer.</summary>
    /// <param name="kind">movie or tv.</param>
    /// <param name="provider">The provider.</param>
    /// <param name="region">The region.</param>
    /// <param name="count">How many.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The titles, the most popular first.</returns>
    public async Task<List<Title>> PopularAsync(string kind, Provider provider, string region, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var titles = new List<Title>();
        var monetization = provider.Monetization.Count > 0 ? provider.Monetization : new List<string> { "flatrate" };
        for (var page = 1; titles.Count < count; page++)
        {
            using var data = await GetAsync(
                "discover/" + kind,
                new Dictionary<string, string>
                {
                    ["watch_region"] = region,
                    ["with_watch_providers"] = string.Join('|', provider.TmdbIds.Select(i => i.ToString(CultureInfo.InvariantCulture))),
                    ["with_watch_monetization_types"] = string.Join('|', monetization),
                    ["sort_by"] = "popularity.desc",
                    ["include_adult"] = "false",
                    ["page"] = page.ToString(CultureInfo.InvariantCulture),
                },
                cancellationToken).ConfigureAwait(false);
            var root = data.RootElement;
            if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                titles.AddRange(results.EnumerateArray().Select(r => TitleOf(kind, r, provider.Key)));
            }

            var pages = root.TryGetProperty("total_pages", out var total) && total.TryGetInt32(out var n) ? n : 0;
            if (page >= pages)
            {
                break;
            }
        }

        return titles.Take(count).ToList();
    }

    /// <summary>A title's details.</summary>
    /// <param name="kind">movie or tv.</param>
    /// <param name="tmdbId">TMDB's id.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The details.</returns>
    public Task<JsonDocument> DetailsAsync(string kind, int tmdbId, CancellationToken cancellationToken)
        => GetAsync(string.Create(CultureInfo.InvariantCulture, $"{kind}/{tmdbId}"), new Dictionary<string, string>(), cancellationToken);

    /// <summary>TMDB's ids of the providers that offer the title, by region and kind of offer.</summary>
    /// <param name="kind">movie or tv.</param>
    /// <param name="tmdbId">TMDB's id.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The offers, keyed by ISO region code.</returns>
    public async Task<Dictionary<string, Dictionary<string, List<int>>>> OffersByRegionAsync(
        string kind,
        int tmdbId,
        CancellationToken cancellationToken)
    {
        using var data = await GetAsync(
            string.Create(CultureInfo.InvariantCulture, $"{kind}/{tmdbId}/watch/providers"),
            new Dictionary<string, string>(),
            cancellationToken).ConfigureAwait(false);
        var byRegion = new Dictionary<string, Dictionary<string, List<int>>>(StringComparer.OrdinalIgnoreCase);
        if (data.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Object)
        {
            foreach (var region in results.EnumerateObject().Where(r => r.Value.ValueKind == JsonValueKind.Object))
            {
                var offers = new Dictionary<string, List<int>>();
                foreach (var offer in region.Value.EnumerateObject().Where(o => o.Value.ValueKind == JsonValueKind.Array))
                {
                    offers[offer.Name] = offer.Value.EnumerateArray()
                        .Where(p => p.TryGetProperty("provider_id", out _))
                        .Select(p => p.GetProperty("provider_id").GetInt32())
                        .ToList();
                }

                byRegion[region.Name] = offers;
            }
        }

        return byRegion;
    }

    /// <summary>TMDB's ids of the providers that offer the title in the region, by kind of offer.</summary>
    /// <param name="kind">movie or tv.</param>
    /// <param name="tmdbId">TMDB's id.</param>
    /// <param name="region">The region.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The offers.</returns>
    public async Task<Dictionary<string, List<int>>> OffersAsync(string kind, int tmdbId, string region, CancellationToken cancellationToken)
    {
        var byRegion = await OffersByRegionAsync(kind, tmdbId, cancellationToken).ConfigureAwait(false);
        return byRegion.TryGetValue(region, out var offers) ? offers : new Dictionary<string, List<int>>();
    }

    /// <summary>[season, episode] of every aired episode (specials, season 0, left out).</summary>
    /// <param name="tmdbId">The series' TMDB id.</param>
    /// <param name="details">Its details.</param>
    /// <param name="today">The day.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The episodes.</returns>
    public async Task<List<int[]>> AiredEpisodesAsync(int tmdbId, JsonElement details, DateOnly today, CancellationToken cancellationToken)
    {
        var episodes = new List<int[]>();
        if (!details.TryGetProperty("seasons", out var seasons) || seasons.ValueKind != JsonValueKind.Array)
        {
            return episodes;
        }

        foreach (var season in seasons.EnumerateArray())
        {
            var number = Int(season, "season_number");
            if (number < 1 || Int(season, "episode_count") == 0)
            {
                continue;
            }

            using var data = await GetAsync(
                string.Create(CultureInfo.InvariantCulture, $"tv/{tmdbId}/season/{number}"),
                new Dictionary<string, string>(),
                cancellationToken).ConfigureAwait(false);
            if (!data.RootElement.TryGetProperty("episodes", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var episode in list.EnumerateArray())
            {
                var aired = Str(episode, "air_date");
                if (aired.Length > 0
                    && DateOnly.TryParse(aired, CultureInfo.InvariantCulture, out var day)
                    && day <= today)
                {
                    episodes.Add(new[] { number, Int(episode, "episode_number") });
                }
            }
        }

        return episodes;
    }

    /// <summary>A title from TMDB's answer (discover or details).</summary>
    /// <param name="kind">movie or tv.</param>
    /// <param name="data">The answer's title.</param>
    /// <param name="provider">The provider's key.</param>
    /// <returns>The title.</returns>
    public static Title TitleOf(string kind, JsonElement data, string provider)
    {
        var name = NameFields.Select(k => Str(data, k)).FirstOrDefault(v => v.Length > 0) ?? string.Empty;
        var date = DateFields.Select(k => Str(data, k)).FirstOrDefault(v => v.Length > 0) ?? string.Empty;
        return new Title(kind, Int(data, "id"), name, date.Length >= 4 ? date[..4] : string.Empty, provider);
    }

    internal static string Str(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    internal static int Int(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt32(out var n) ? n : 0;
}
