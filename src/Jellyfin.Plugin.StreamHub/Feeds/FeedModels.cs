// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;
using System.Text.Json.Serialization;

// Read from JSON only: the lists are set by the deserializer.
#pragma warning disable CA2227

namespace Jellyfin.Plugin.StreamHub.Feeds;

/// <summary>A feed in StreamHub's format: its videos.</summary>
public class FeedDocument
{
    /// <summary>Gets or sets the videos.</summary>
    [JsonPropertyName("items")]
    public List<FeedItem> Items { get; set; } = new();
}

/// <summary>A video of a feed.</summary>
public class FeedItem
{
    /// <summary>Gets or sets its id, unique and lasting in the feed (its folder keeps it).</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets its title.</summary>
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets its description; empty: none.</summary>
    [JsonPropertyName("overview")]
    public string Overview { get; set; } = string.Empty;

    /// <summary>Gets or sets the folders it is in below the library, "/" between them (e.g. Children/Songs); empty: the top.</summary>
    [JsonPropertyName("collection")]
    public string Collection { get; set; } = string.Empty;

    /// <summary>Gets or sets its date (YYYY-MM-DD, a longer ISO time is cut); empty: none.</summary>
    [JsonPropertyName("published")]
    public string Published { get; set; } = string.Empty;

    /// <summary>Gets or sets its length in seconds; 0: unknown (Jellyfin finds it on playing).</summary>
    [JsonPropertyName("duration")]
    public int Duration { get; set; }

    /// <summary>Gets or sets its picture's address (JPEG or PNG); empty: Jellyfin makes one.</summary>
    [JsonPropertyName("image")]
    public string Image { get; set; } = string.Empty;

    /// <summary>Gets or sets the video's address, which Jellyfin plays as it is.</summary>
    [JsonPropertyName("video")]
    public string Video { get; set; } = string.Empty;

    /// <summary>Gets or sets its subtitles (WebVTT or SubRip) by language code.</summary>
    [JsonPropertyName("subtitles")]
    public Dictionary<string, string> Subtitles { get; set; } = new();
}

/// <summary>What a feed's sync did.</summary>
public class FeedReport
{
    /// <summary>Gets or sets the videos the feed lists.</summary>
    public int Items { get; set; }

    /// <summary>Gets or sets the videos written or changed.</summary>
    public int Written { get; set; }

    /// <summary>Gets or sets the videos removed (no longer in the feed).</summary>
    public int Removed { get; set; }

    /// <summary>Gets the notes (videos left out).</summary>
    public List<string> Notes { get; } = new();
}
