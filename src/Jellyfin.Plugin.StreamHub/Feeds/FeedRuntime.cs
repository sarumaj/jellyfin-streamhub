// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Catalog;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;

namespace Jellyfin.Plugin.StreamHub.Feeds;

/// <summary>
/// Gives a feed's video or a share link's program (a .strm file in the plugin's folders) its
/// length from its NFO. Jellyfin reads a video's length from ffprobe only, never from an NFO, and
/// does not probe a .strm's remote address: without this, the items have no length. A length
/// ffprobe found (a library that probes remote content) stays. An item without one counts as
/// changed, so a scan gives the items that are there already their length too.
/// </summary>
public class FeedRuntime : ICustomMetadataProvider<Video>, IHasItemChangeMonitor, IHasOrder, IForcedProvider
{
    /// <inheritdoc />
    public string Name => "StreamHub length";

    /// <inheritdoc />
    public int Order => 1000;

    /// <summary>The length an NFO the plugin wrote gives, in ticks: its seconds, else its minutes.</summary>
    /// <param name="nfo">The NFO's path.</param>
    /// <returns>The ticks, or null without a file or a length.</returns>
    public static long? TicksOf(string nfo)
    {
        if (!File.Exists(nfo))
        {
            return null;
        }

        XDocument document;
        try
        {
            document = XDocument.Load(nfo);
        }
        catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (int.TryParse(document.Descendants("durationinseconds").FirstOrDefault()?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds).Ticks;
        }

        return int.TryParse(document.Root?.Element("runtime")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes).Ticks
            : null;
    }

    /// <summary>Whether a path is a .strm file in the plugin's folders.</summary>
    /// <param name="path">The item's path.</param>
    /// <param name="root">The plugin's folders' root (the catalog's).</param>
    /// <returns>Whether it is.</returns>
    public static bool IsOurs(string? path, string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return path is not null && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
            && Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
        => item is Video video && Wanted(video) is not null;

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Video item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (Wanted(item) is not { } ticks)
        {
            return Task.FromResult(ItemUpdateType.None);
        }

        item.RunTimeTicks = ticks;
        return Task.FromResult(ItemUpdateType.MetadataImport);
    }

    private static long? Wanted(Video item)
    {
        var config = Plugin.Instance?.Configuration;
        return config is null || item.RunTimeTicks is > 0 || !IsOurs(item.Path, CatalogSyncTask.Root(config))
            ? null
            : TicksOf(Path.ChangeExtension(item.Path, ".nfo"));
    }
}
