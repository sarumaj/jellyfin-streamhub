// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;

// Jellyfin keeps the settings with XmlSerializer, which needs settable lists.
#pragma warning disable CA2227

namespace Jellyfin.Plugin.StreamHub.Configuration;

/// <summary>A streaming service whose titles the catalog holds.</summary>
public class Provider
{
    /// <summary>Gets or sets the short key (tags provider:&lt;key&gt;).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the name the web client shows.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets TMDB's ids of the provider (its ad tiers too).</summary>
    public List<int> TmdbIds { get; set; } = new();

    /// <summary>Gets or sets TMDB's kinds of offer that count: flatrate (a subscription), free, ads; empty: flatrate.</summary>
    public List<string> Monetization { get; set; } = new();

    /// <summary>Gets or sets the provider's TMDB watch region (ISO country code, e.g. PL); empty: the catalog's Region.</summary>
    public string Region { get; set; } = string.Empty;

    /// <summary>Gets or sets Wikidata's property of the provider's own film id (e.g. P1874), empty: none.</summary>
    public string WikidataMovie { get; set; } = string.Empty;

    /// <summary>Gets or sets Wikidata's property of the provider's own series id, empty: none.</summary>
    public string WikidataSeries { get; set; } = string.Empty;

    /// <summary>Gets or sets a film's page, {id} its own id; empty: the search.</summary>
    public string MovieUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets a series' page, {id} its own id; empty: the search.</summary>
    public string SeriesUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the provider's search, {title} the title.</summary>
    public string SearchUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets its app on Android TV (the Play Store id).</summary>
    public string AndroidTvApp { get; set; } = string.Empty;

    /// <summary>Gets or sets its app on Apple TV (the bundle id).</summary>
    public string AppleTvApp { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the TVs' apps open the title pages (else the app alone).</summary>
    public bool TvLinks { get; set; } = true;

    /// <summary>Gets or sets MediathekViewWeb's channel (ARD, ZDF), empty: not a Mediathek.</summary>
    public string Mediathek { get; set; } = string.Empty;

    /// <summary>Gets or sets its own number of popular films, 0: the plugin's.</summary>
    public int PopularMovies { get; set; }

    /// <summary>Gets or sets its own number of popular series, 0: the plugin's.</summary>
    public int PopularSeries { get; set; }
}

/// <summary>A TV that "Play on TV" offers, reached by tv-bridge.</summary>
public class Tv
{
    /// <summary>Gets or sets its name in tv-bridge.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the button's label.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Gets or sets its kind: android or apple.</summary>
    public string Kind { get; set; } = "android";
}
