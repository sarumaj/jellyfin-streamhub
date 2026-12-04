// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;

#pragma warning disable CA2227 // a JSON answer, set once

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>The web script's settings.</summary>
public class ScriptSettings
{
    /// <summary>Gets or sets the providers by key.</summary>
    public Dictionary<string, ScriptProvider> Providers { get; set; } = new();

    /// <summary>Gets or sets the TVs (none without tv-bridge).</summary>
    public List<ScriptTv> Tvs { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether a feed's video may be saved into the library.</summary>
    public bool FeedSaving { get; set; }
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
