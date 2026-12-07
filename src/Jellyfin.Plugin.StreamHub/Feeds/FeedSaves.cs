// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;

namespace Jellyfin.Plugin.StreamHub.Feeds;

/// <summary>A feed video's saved copy: where it goes, what it downloads and copies.</summary>
/// <param name="Feed">The feed it is from.</param>
/// <param name="Video">The video's address (the .strm file's).</param>
/// <param name="Target">The saved video's path.</param>
/// <param name="Copies">The files beside the .strm that go beside it (NFO, picture, subtitles).</param>
public record FeedSave(Feed Feed, Uri Video, string Target, IReadOnlyList<string> Copies);

/// <summary>
/// Saving a feed's video: its copy keeps the feed's folders, below the saved videos' folder in one
/// named after the feed's library ("Saved videos/jw.org/Children/Songs/Title [id]/Title.mp4"), so
/// it stays when the feed drops the video. No Jellyfin types: tested with folders.
/// </summary>
public static class FeedSaves
{
    /// <summary>The saved videos' folder: the settings', else the plugin's data folder.</summary>
    /// <param name="config">The settings.</param>
    /// <returns>The folder.</returns>
    public static string Root(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.FeedSaveFolder.Length > 0
            ? config.FeedSaveFolder
            : Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "saved");
    }

    /// <summary>What saving the video at that path means; null for a path that is no feed's video.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="path">The item's path (a .strm file in a feed's folder).</param>
    /// <returns>The save, or null.</returns>
    public static FeedSave? Of(PluginConfiguration config, string? path)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (path is null || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
        {
            return null;
        }

        var full = Path.GetFullPath(path);
        foreach (var feed in config.Feeds.Where(f => FeedSync.Clean(f.Key).Length > 0 && f.Library.Length > 0))
        {
            var root = Path.GetFullPath(FeedSyncTask.Root(config, feed)) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.Ordinal))
            {
                continue;
            }

            if (!Uri.TryCreate(File.ReadAllText(full).Trim(), UriKind.Absolute, out var video)
                || (video.Scheme != Uri.UriSchemeHttps && video.Scheme != Uri.UriSchemeHttp)
                || video.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || video.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var folder = Path.GetDirectoryName(full)!;
            var relative = Path.GetRelativePath(root, folder);
            var name = Path.GetFileNameWithoutExtension(full);
            var target = Path.Combine(Root(config), FeedSync.Clean(feed.Library), relative, name + ".mp4");
            var copies = Directory.EnumerateFiles(folder)
                .Where(f => Path.GetFileName(f) == "folder.jpg"
                            || (Path.GetFileName(f).StartsWith(name + ".", StringComparison.Ordinal)
                                && (f.EndsWith(".nfo", StringComparison.Ordinal) || f.EndsWith(".vtt", StringComparison.Ordinal) || f.EndsWith(".srt", StringComparison.Ordinal))))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
            return new FeedSave(feed, video, target, copies);
        }

        return null;
    }
}
