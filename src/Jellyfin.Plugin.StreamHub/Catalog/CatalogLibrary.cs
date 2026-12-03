// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Api;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>
/// Jellyfin's side of the catalog: its two libraries (made once, on the catalog's folders),
/// their scan, and each placeholder's tags and provider ids, as the state has them. Not through a
/// file (Jellyfin reads a changed NFO only on a full refresh and keeps old provider ids then),
/// but on the items themselves.
/// </summary>
public class CatalogLibrary
{
    /// <summary>The tag of every catalog title.</summary>
    public const string Tag = "streamhub";

    /// <summary>The tag of a title no provider offers any more.</summary>
    public const string TagEnded = "streamhub:ended";

    /// <summary>The prefix of a title's provider tag (provider:&lt;key&gt;).</summary>
    public const string ProviderTagPrefix = "provider:";

    private readonly ILibraryManager _library;

    /// <summary>Gets or sets how long marking waits for the scan's items (tests shorten it).</summary>
    internal static TimeSpan WaitForItems { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets how often it looks.</summary>
    internal static TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Initializes a new instance of the <see cref="CatalogLibrary"/> class.</summary>
    /// <param name="library">Jellyfin's library manager.</param>
    public CatalogLibrary(ILibraryManager library)
    {
        _library = library;
    }

    /// <summary>Makes the catalog's libraries where they are missing, on the catalog's folders.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="root">The catalog's folder.</param>
    /// <returns>A task.</returns>
    public async Task EnsureLibrariesAsync(PluginConfiguration config, string root)
    {
        ArgumentNullException.ThrowIfNull(config);
        var existing = _library.GetVirtualFolders().Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, kind, type) in new[]
        {
            (config.MoviesLibrary, "movie", CollectionTypeOptions.movies),
            (config.SeriesLibrary, "tv", CollectionTypeOptions.tvshows),
        })
        {
            var path = Path.Combine(root, CatalogFiles.KindFolder[kind]);
            Directory.CreateDirectory(path);
            if (existing.Contains(name))
            {
                continue;
            }

            // Placeholders have no video: nothing to extract; the plugin scans after its runs.
            var options = new LibraryOptions
            {
                PathInfos = new[] { new MediaPathInfo(path) },
                EnableRealtimeMonitor = false,
                EnableChapterImageExtraction = false,
                ExtractChapterImagesDuringLibraryScan = false,
                EnableTrickplayImageExtraction = false,
                ExtractTrickplayImagesDuringLibraryScan = false,
                SaveLocalMetadata = false,
                PreferredMetadataLanguage = config.Language,
                MetadataCountryCode = config.Region,
            };
            await _library.AddVirtualFolder(name, type, options, refreshLibrary: true).ConfigureAwait(false);
        }
    }

    /// <summary>Scans the libraries, then sets each placeholder's tags and provider ids.</summary>
    /// <param name="state">The state.</param>
    /// <param name="root">The catalog's folder.</param>
    /// <param name="progress">The task's progress.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>How many items were changed.</returns>
    public async Task<int> MarkAsync(CatalogState state, string root, IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        await _library.ValidateMediaLibrary(progress, cancellationToken).ConfigureAwait(false);
        var items = Placeholders();

        // A library made in this run gets its items a while after the scan (Jellyfin 12.4): wait for
        // every title, at most WaitForItems; one still missing is marked by the next run.
        for (var waited = TimeSpan.Zero; waited < WaitForItems; waited += PollInterval)
        {
            var found = items.Select(i => CatalogFiles.KeyOfPath(i.Path, root)).Where(k => k is not null).ToHashSet();
            if (state.Titles.Keys.All(found.Contains))
            {
                break;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            items = Placeholders();
        }

        var changed = 0;
        foreach (var item in items)
        {
            var key = CatalogFiles.KeyOfPath(item.Path, root);
            if (key is null || !state.Titles.TryGetValue(key, out var entry))
            {
                continue;
            }

            var (tags, ids) = Wanted(item.Tags, item.ProviderIds, entry);
            if (tags.SequenceEqual(item.Tags) && Same(ids, item.ProviderIds))
            {
                continue;
            }

            item.Tags = tags;
            item.ProviderIds = ids;
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            changed++;
        }

        return changed;
    }

    private IReadOnlyList<BaseItem> Placeholders() => _library.GetItemList(new InternalItemsQuery
    {
        Recursive = true,
        IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode },
    });

    /// <summary>An item's tags and provider ids as they should be: its own, with the catalog's set.</summary>
    /// <param name="tags">Its tags.</param>
    /// <param name="providerIds">Its provider ids.</param>
    /// <param name="entry">Its title in the state.</param>
    /// <returns>The tags and ids.</returns>
    public static (string[] Tags, Dictionary<string, string> Ids) Wanted(
        IEnumerable<string>? tags, IReadOnlyDictionary<string, string>? providerIds, TitleState entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var own = (tags ?? Array.Empty<string>())
            .Where(t => t != Tag && t != TagEnded && !t.StartsWith(ProviderTagPrefix, StringComparison.Ordinal));
        var ours = new List<string> { Tag, ProviderTagPrefix + entry.Provider };
        if (entry.Ended is not null)
        {
            ours.Add(TagEnded);
        }

        var ids = (providerIds ?? new Dictionary<string, string>())
            .Where(p => p.Key != StreamHubController.ProviderIdKey && p.Key != StreamHubController.ProviderTitleIdKey)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        ids[StreamHubController.ProviderIdKey] = entry.Provider;
        if (entry.ProviderId.Length > 0)
        {
            ids[StreamHubController.ProviderTitleIdKey] = entry.ProviderId;
        }

        return (own.Concat(ours).ToArray(), ids);
    }

    private static bool Same(Dictionary<string, string> wanted, Dictionary<string, string>? have)
        => have is not null && wanted.Count == have.Count && wanted.All(p => have.TryGetValue(p.Key, out var v) && v == p.Value);
}
