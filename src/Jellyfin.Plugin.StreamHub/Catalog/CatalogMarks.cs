// SPDX-License-Identifier: GPL-3.0-or-later

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>
/// Puts a catalog title's marks (its tags, its provider ids) on it at every metadata refresh, as
/// the last provider: a refresh that replaces all metadata takes Jellyfin's tags and ids away,
/// and this gives them back at once, not only at the next sync. It runs whatever a library's
/// metadata settings are (a forced provider); items outside the catalog stay as they are.
/// </summary>
public class CatalogMarks :
    ICustomMetadataProvider<Movie>,
    ICustomMetadataProvider<Series>,
    ICustomMetadataProvider<Season>,
    ICustomMetadataProvider<Episode>,
    IHasOrder,
    IForcedProvider
{
    /// <inheritdoc />
    public string Name => "StreamHub";

    /// <inheritdoc />
    public int Order => 1000;

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Mark(item));

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Series item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Mark(item));

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Season item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Mark(item));

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Mark(item));

    private static ItemUpdateType Mark(BaseItem item)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return ItemUpdateType.None;
        }

        var key = CatalogFiles.KeyOfPath(item.Path, CatalogSyncTask.Root(config));
        if (key is null || !CatalogStateStore.Load(CatalogStateStore.StatePath()).Titles.TryGetValue(key, out var entry))
        {
            return ItemUpdateType.None;
        }

        var (tags, ids) = CatalogLibrary.Wanted(item.Tags, item.ProviderIds, entry);
        if (tags.SequenceEqual(item.Tags ?? System.Array.Empty<string>())
            && ids.Count == item.ProviderIds.Count
            && ids.All(p => item.ProviderIds.TryGetValue(p.Key, out var v) && v == p.Value))
        {
            return ItemUpdateType.None;
        }

        item.Tags = tags;
        item.ProviderIds = ids;
        return ItemUpdateType.MetadataEdit;
    }
}
