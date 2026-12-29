// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;

#pragma warning disable CA2227 // a JSON answer, set once

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>The web script's settings.</summary>
public class ScriptSettings
{
    /// <summary>Gets or sets the providers by key.</summary>
    public Dictionary<string, ScriptProvider> Providers { get; set; } = new();

    /// <summary>Gets or sets the TVs (none without tv-bridge).</summary>
    public List<ScriptTv> Tvs { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether a feed's video or a share link's program may be saved into the library.</summary>
    public bool FeedSaving { get; set; }

    /// <summary>Builds the browser-safe settings from the plugin's configuration.</summary>
    /// <param name="config">The plugin's configuration.</param>
    /// <param name="hasShareLinks">Whether share links are in use (their programs may be saved too).</param>
    /// <returns>The web script's settings, without secrets.</returns>
    public static ScriptSettings From(PluginConfiguration config, bool hasShareLinks = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new ScriptSettings
        {
            Providers = config.Providers.ToDictionary(
                p => p.Key,
                p => new ScriptProvider
                {
                    Name = p.Name,
                    MovieUrl = p.MovieUrl,
                    SeriesUrl = p.SeriesUrl,
                    SearchUrl = p.SearchUrl,
                    Mediathek = config.MediathekSaving && p.Mediathek.Length > 0,
                }),
            FeedSaving = config.FeedSaving || (config.ShareLinkSaving && hasShareLinks),
            Tvs = config.TvBridgeUrl.Length == 0
                ? new()
                : config.Tvs.Select(t => new ScriptTv { Name = t.Name, Label = t.Label.Length > 0 ? t.Label : t.Name }).ToList(),
        };
    }
}

/// <summary>A provider as the script needs it.</summary>
public class ScriptProvider
{
    /// <summary>Gets or sets its name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a film's page ({id}).</summary>
    public string MovieUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets a series' page ({id}).</summary>
    public string SeriesUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets its search ({title}).</summary>
    public string SearchUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether its videos can be saved (a Mediathek).</summary>
    public bool Mediathek { get; set; }
}

/// <summary>A TV as the script offers it.</summary>
public class ScriptTv
{
    /// <summary>Gets or sets its name (tv-bridge's).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets its label.</summary>
    public string Label { get; set; } = string.Empty;
}
