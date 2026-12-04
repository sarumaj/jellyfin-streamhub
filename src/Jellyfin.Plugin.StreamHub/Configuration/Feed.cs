// SPDX-License-Identifier: GPL-3.0-or-later

namespace Jellyfin.Plugin.StreamHub.Configuration;

/// <summary>
/// A feed of videos that play as they are (MP4 and the like, at addresses anyone may fetch), in a
/// library of its own: a file or address in StreamHub's feed format (README, Feeds), which
/// something else writes from wherever the videos come from.
/// </summary>
public class Feed
{
    /// <summary>Gets or sets the short key (its folder below the catalog's).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the library's name (made by the plugin).</summary>
    public string Library { get; set; } = string.Empty;

    /// <summary>Gets or sets where the feed is: a file Jellyfin reads, or an http(s) address.</summary>
    public string Source { get; set; } = string.Empty;
}
