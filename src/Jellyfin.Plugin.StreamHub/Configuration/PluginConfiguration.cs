// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

// Jellyfin keeps the settings with XmlSerializer, which needs settable lists.
#pragma warning disable CA2227

namespace Jellyfin.Plugin.StreamHub.Configuration;

/// <summary>The plugin's settings, kept by Jellyfin (its settings page edits them).</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the country whose offers count (ISO 3166-1, e.g. DE, US, GB).</summary>
    public string Region { get; set; } = "US";

    /// <summary>Gets or sets TMDB's API key (a v3 key, or a v4 read access token). Empty: no catalog.</summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the language of the catalog's metadata (e.g. en, de).</summary>
    public string Language { get; set; } = "en";

    /// <summary>Gets or sets how many of each provider's most popular films the catalog holds.</summary>
    public int PopularMovies { get; set; } = 100;

    /// <summary>Gets or sets how many of each provider's most popular series the catalog holds.</summary>
    public int PopularSeries { get; set; } = 30;

    /// <summary>Gets or sets how many days a title no provider offers any more stays, marked ended.</summary>
    public int GraceDays { get; set; } = 14;

    /// <summary>Gets or sets titles to hold besides the popular ones, if a provider offers them: movie:&lt;TMDB id&gt; or tv:&lt;id&gt;.</summary>
    public List<string> Titles { get; set; } = new();

    /// <summary>Gets or sets the catalog's library of films (made by the plugin).</summary>
    public string MoviesLibrary { get; set; } = "Streaming films";

    /// <summary>Gets or sets the catalog's library of series.</summary>
    public string SeriesLibrary { get; set; } = "Streaming series";

    /// <summary>Gets or sets the folder of the placeholders; empty: the plugin's data folder.</summary>
    public string CatalogPath { get; set; } = string.Empty;

    /// <summary>Gets or sets TMDB's API address; empty: TMDB's (another for tests).</summary>
    public string TmdbApiUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets Wikidata's SPARQL address; empty: Wikidata's (another for tests).</summary>
    public string WikidataUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets MediathekViewWeb's API address; empty: MediathekViewWeb's (another for tests).</summary>
    public string MediathekApiUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the providers, in order of preference: a title several offer belongs to the
    /// first. The presets (<see cref="ProviderPresets"/>) on the first start.
    /// </summary>
    public List<Provider> Providers { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether the presets were put in (once, on the first start).</summary>
    public bool Initialized { get; set; }

    /// <summary>Gets or sets the address of tv-bridge (the sidecar that opens titles on TVs); empty: none.</summary>
    public string TvBridgeUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the address of a second tv-bridge, used when the first does not answer
    /// (e.g. the first in the home network, this one routed to the TVs); empty: none.</summary>
    public string TvBridgeFallbackUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the key tv-bridge wants (its TV_BRIDGE_TOKEN; the same for both).</summary>
    public string TvBridgeToken { get; set; } = string.Empty;

    /// <summary>Gets or sets the TVs "Play on TV" offers.</summary>
    public List<Tv> Tvs { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether Mediathek titles (ARD, ZDF) can be saved into the library.</summary>
    public bool MediathekSaving { get; set; }

    /// <summary>Gets or sets the folder saved Mediathek videos go to (a folder of one of Jellyfin's libraries).</summary>
    public string MediathekFolder { get; set; } = string.Empty;

    /// <summary>Gets or sets the feeds of videos that play as they are, each in a library of its own.</summary>
    public List<Feed> Feeds { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether people may save a feed's video into the library (downloaded once).</summary>
    public bool FeedSaving { get; set; }

    /// <summary>Gets or sets the folder of the saved feed videos (in a library of its own); empty: the plugin's data folder.</summary>
    public string FeedSaveFolder { get; set; } = string.Empty;

    /// <summary>Gets or sets the name of the saved feed videos' library (home videos, made by the plugin).</summary>
    public string FeedSaveLibrary { get; set; } = "Saved videos";

    /// <summary>Gets or sets the share links whose programs play from the library (README, Share
    /// links): the settings page edits them.</summary>
    public List<ShareLink> ShareLinks { get; set; } = new();

    /// <summary>Gets or sets the ids of the links a seed file (STREAMHUB_SHARE_LINKS_FILE) added:
    /// each is added once, so an edit or removal on the settings page stays.</summary>
    public List<string> ShareLinkSeeds { get; set; } = new();

    /// <summary>Gets or sets the library of the share links' programs (home videos, made by the plugin).</summary>
    public string ShareLinksLibrary { get; set; } = "Shared programs";

    /// <summary>Gets or sets a value indicating whether people may save a share link's program into the library.</summary>
    public bool ShareLinkSaving { get; set; } = true;

    /// <summary>Gets or sets the folder of the saved programs; empty: the plugin's data folder.</summary>
    public string ShareLinkSaveFolder { get; set; } = string.Empty;

    /// <summary>Gets or sets the library of the saved programs (home videos, made by the plugin).</summary>
    public string ShareLinkSaveLibrary { get; set; } = "Saved shared programs";
}
