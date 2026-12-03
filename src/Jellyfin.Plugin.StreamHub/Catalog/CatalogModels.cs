// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;

#pragma warning disable CA2227 // the state's JSON, read and written whole

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>A title one of the providers offers now.</summary>
/// <param name="Kind">movie or tv.</param>
/// <param name="TmdbId">TMDB's id.</param>
/// <param name="Name">Its title.</param>
/// <param name="Year">Its year, "" if unknown.</param>
/// <param name="Provider">The provider's key (the first in the settings' order that offers it).</param>
public record Title(string Kind, int TmdbId, string Name, string Year, string Provider)
{
    /// <summary>Gets its key in the state: kind and TMDB id.</summary>
    public string Key => string.Create(CultureInfo.InvariantCulture, $"{Kind}:{TmdbId}");
}

/// <summary>The catalog's state between runs (catalog-state.json in the plugin's data folder).</summary>
public class CatalogState
{
    /// <summary>Gets or sets the titles the catalog holds, by key.</summary>
    public Dictionary<string, TitleState> Titles { get; set; } = new();

    /// <summary>Gets or sets the providers' own ids found on Wikidata, by key.</summary>
    public Dictionary<string, WikidataState> Wikidata { get; set; } = new();

    /// <summary>Gets or sets the aired episodes of each series, by key.</summary>
    public Dictionary<string, EpisodesState> Episodes { get; set; } = new();
}

/// <summary>A title of the catalog.</summary>
public class TitleState
{
    /// <summary>Gets or sets its folder's name.</summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary>Gets or sets its provider's key.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Gets or sets the provider's own id of it, "" if unknown.</summary>
    public string ProviderId { get; set; } = string.Empty;

    /// <summary>Gets or sets the day no provider offered it any more, null while one does.</summary>
    public DateOnly? Ended { get; set; }
}

/// <summary>A provider's own id of a title, as Wikidata had it.</summary>
public class WikidataState
{
    /// <summary>Gets or sets the provider it was looked up for.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Gets or sets the id, "" if Wikidata has none.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the day it was looked up.</summary>
    public DateOnly Checked { get; set; }
}

/// <summary>A series' aired episodes.</summary>
public class EpisodesState
{
    /// <summary>Gets or sets its last aired episode as TMDB had it (a change fetches them again).</summary>
    public string Marker { get; set; } = string.Empty;

    /// <summary>Gets or sets the episodes: [season, episode].</summary>
    public List<int[]> Episodes { get; set; } = new();
}

/// <summary>What a run did.</summary>
public class CatalogReport
{
    /// <summary>Gets or sets the titles the providers offer.</summary>
    public int Titles { get; set; }

    /// <summary>Gets or sets the folders written or changed.</summary>
    public int Written { get; set; }

    /// <summary>Gets or sets the titles no provider offers, kept for the grace days.</summary>
    public int Ended { get; set; }

    /// <summary>Gets or sets the titles removed after the grace days.</summary>
    public int Removed { get; set; }

    /// <summary>Gets or sets Jellyfin's items whose tags or provider ids were set.</summary>
    public int Updated { get; set; }

    /// <summary>Gets the run's notes (titles left out).</summary>
    public List<string> Messages { get; } = new();
}
