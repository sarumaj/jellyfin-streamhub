// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>
/// One run of the catalog: the titles the providers offer now (TMDB's discover, which uses
/// JustWatch's data, and the titles the settings name), the providers' own ids of them
/// (Wikidata), their placeholders in the catalog's folder, and the titles no provider offers any
/// more, kept marked for the grace days, then removed. Jellyfin's side (the libraries, the items'
/// tags and provider ids) is <see cref="CatalogLibrary"/>'s.
/// </summary>
public class CatalogSync
{
    /// <summary>Wikidata's ids are looked up again after this many days.</summary>
    public const int WikidataMaxAgeDays = 30;

    /// <summary>TMDB ids per Wikidata query.</summary>
    public const int WikidataBatch = 150;

    private static readonly string[] Kinds = { "movie", "tv" };

    private readonly TmdbClient _tmdb;
    private readonly WikidataClient _wikidata;
    private readonly PluginConfiguration _config;
    private readonly string _root;
    private readonly DateOnly _today;

    /// <summary>Initializes a new instance of the <see cref="CatalogSync"/> class.</summary>
    /// <param name="tmdb">TMDB.</param>
    /// <param name="wikidata">Wikidata.</param>
    /// <param name="config">The settings.</param>
    /// <param name="root">The catalog's folder.</param>
    /// <param name="today">The day.</param>
    public CatalogSync(TmdbClient tmdb, WikidataClient wikidata, PluginConfiguration config, string root, DateOnly today)
    {
        _tmdb = tmdb;
        _wikidata = wikidata;
        _config = config;
        _root = root;
        _today = today;
    }

    /// <summary>Places the wanted titles and ages out the others.</summary>
    /// <param name="state">The state, changed.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>What it did.</returns>
    public async Task<CatalogReport> RunAsync(CatalogState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        var report = new CatalogReport();
        var wanted = await WantedTitlesAsync(report, cancellationToken).ConfigureAwait(false);
        report.Titles = wanted.Count;
        var ids = await ProviderTitleIdsAsync(wanted.Values.ToList(), state, cancellationToken).ConfigureAwait(false);
        foreach (var (key, title) in wanted)
        {
            var episodes = title.Kind == "tv"
                ? await EpisodesAsync(title, state, cancellationToken).ConfigureAwait(false)
                : new List<int[]>();
            var folder = CatalogFiles.FolderName(title);
            var kindFolder = Path.Combine(_root, CatalogFiles.KindFolder[title.Kind]);
            if (state.Titles.TryGetValue(key, out var old) && old.Folder != folder && old.Folder.Length > 0)
            {
                // Renamed (TMDB corrected the title): the old folder goes, Jellyfin makes a new item.
                DeleteFolder(Path.Combine(kindFolder, old.Folder));
            }

            if (CatalogFiles.Write(Path.Combine(kindFolder, folder), CatalogFiles.Wanted(title, episodes)))
            {
                report.Written++;
            }

            state.Titles[key] = new TitleState
            {
                Folder = folder,
                Provider = title.Provider,
                ProviderId = ids.GetValueOrDefault(key, string.Empty),
            };
        }

        AgeOut(state, wanted, report);
        return report;
    }

    /// <summary>Every title to hold now, by key; the first provider (in the settings' order) wins.</summary>
    /// <param name="report">The run's report (its notes).</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The titles.</returns>
    public async Task<Dictionary<string, Title>> WantedTitlesAsync(CatalogReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        var wanted = new Dictionary<string, Title>();
        foreach (var provider in _config.Providers.Where(p => p.TmdbIds.Count > 0))
        {
            foreach (var kind in Kinds)
            {
                var count = kind == "movie"
                    ? (provider.PopularMovies > 0 ? provider.PopularMovies : _config.PopularMovies)
                    : (provider.PopularSeries > 0 ? provider.PopularSeries : _config.PopularSeries);
                if (count <= 0)
                {
                    continue;
                }

                foreach (var title in await _tmdb.PopularAsync(kind, provider, RegionOf(provider), count, cancellationToken).ConfigureAwait(false))
                {
                    wanted.TryAdd(title.Key, title);
                }
            }
        }

        foreach (var entry in _config.Titles)
        {
            var parts = entry.Split(':', 2);
            if (parts.Length != 2 || !Kinds.Contains(parts[0]) || !int.TryParse(parts[1], CultureInfo.InvariantCulture, out var tmdbId))
            {
                report.Messages.Add($"{entry}: not movie:<id> or tv:<id>, left out");
                continue;
            }

            var kind = parts[0];
            if (wanted.ContainsKey(entry))
            {
                continue;
            }

            var offersByRegion = await _tmdb.OffersByRegionAsync(kind, tmdbId, cancellationToken).ConfigureAwait(false);
            var provider = _config.Providers.FirstOrDefault(p =>
                offersByRegion.TryGetValue(RegionOf(p), out var offers)
                && (p.Monetization.Count > 0 ? p.Monetization : new List<string> { "flatrate" })
                    .Any(o => offers.TryGetValue(o, out var listed) && listed.Any(p.TmdbIds.Contains)));
            if (provider is null)
            {
                var regions = _config.Providers.Select(RegionOf).Distinct(StringComparer.OrdinalIgnoreCase);
                report.Messages.Add($"{entry}: on none of the providers in {string.Join(", ", regions)}, left out");
                continue;
            }

            using var details = await _tmdb.DetailsAsync(kind, tmdbId, cancellationToken).ConfigureAwait(false);
            var title = TmdbClient.TitleOf(kind, details.RootElement, provider.Key);
            wanted[title.Key] = title;
        }

        return wanted;
    }

    /// <summary>The providers' own ids of the titles (from Wikidata, cached in the state), by key.</summary>
    /// <param name="titles">The titles.</param>
    /// <param name="state">The state.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The ids found.</returns>
    public async Task<Dictionary<string, string>> ProviderTitleIdsAsync(List<Title> titles, CatalogState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(state);
        var providers = _config.Providers.ToDictionary(p => p.Key);
        var stale = titles.Where(t =>
            !state.Wikidata.TryGetValue(t.Key, out var cached)
            || _today.DayNumber - cached.Checked.DayNumber >= WikidataMaxAgeDays
            || cached.Provider != t.Provider).ToList();
        foreach (var kind in Kinds)
        {
            var todo = stale.Where(t => t.Kind == kind && providers.TryGetValue(t.Provider, out var p) && Property(p, kind).Length > 0).ToList();
            foreach (var batch in todo.Chunk(WikidataBatch))
            {
                var found = await _wikidata.IdsAsync(
                    kind, batch.ToDictionary(t => t.TmdbId, t => Property(providers[t.Provider], kind)), cancellationToken).ConfigureAwait(false);
                foreach (var title in batch)
                {
                    state.Wikidata[title.Key] = new WikidataState
                    {
                        Provider = title.Provider,
                        Id = found.GetValueOrDefault(title.TmdbId, string.Empty),
                        Checked = _today,
                    };
                }
            }

            foreach (var title in stale.Where(t => t.Kind == kind && !todo.Contains(t)))
            {
                state.Wikidata[title.Key] = new WikidataState { Provider = title.Provider, Checked = _today };
            }
        }

        return titles
            .Where(t => state.Wikidata.TryGetValue(t.Key, out var c) && c.Id.Length > 0)
            .ToDictionary(t => t.Key, t => state.Wikidata[t.Key].Id);
    }

    private string RegionOf(Provider provider)
        => string.IsNullOrWhiteSpace(provider.Region) ? _config.Region : provider.Region.Trim().ToUpperInvariant();

    private static string Property(Provider provider, string kind) => kind == "movie" ? provider.WikidataMovie : provider.WikidataSeries;

    private async Task<List<int[]>> EpisodesAsync(Title title, CatalogState state, CancellationToken cancellationToken)
    {
        using var details = await _tmdb.DetailsAsync("tv", title.TmdbId, cancellationToken).ConfigureAwait(false);
        var root = details.RootElement;
        var last = root.TryGetProperty("last_episode_to_air", out var l) && l.ValueKind == JsonValueKind.Object ? l : default;
        var marker = last.ValueKind == JsonValueKind.Object
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{TmdbClient.Int(last, "season_number")}x{TmdbClient.Int(last, "episode_number")}@{TmdbClient.Str(last, "air_date")}")
            : string.Empty;
        if (state.Episodes.TryGetValue(title.Key, out var cached) && cached.Marker == marker)
        {
            return cached.Episodes;
        }

        var episodes = await _tmdb.AiredEpisodesAsync(title.TmdbId, root, _today, cancellationToken).ConfigureAwait(false);
        state.Episodes[title.Key] = new EpisodesState { Marker = marker, Episodes = episodes };
        return episodes;
    }

    private void AgeOut(CatalogState state, Dictionary<string, Title> wanted, CatalogReport report)
    {
        foreach (var key in state.Titles.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
        {
            var entry = state.Titles[key];
            entry.Ended ??= _today;
            if (_today.DayNumber - entry.Ended.Value.DayNumber < _config.GraceDays)
            {
                report.Ended++;
                continue;
            }

            var kind = key.Split(':', 2)[0];
            DeleteFolder(Path.Combine(_root, CatalogFiles.KindFolder[kind], entry.Folder));
            state.Titles.Remove(key);
            state.Episodes.Remove(key);
            report.Removed++;
        }
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
