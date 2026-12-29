// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Serialization;
using System.Xml.Serialization;

namespace Jellyfin.Plugin.StreamHub.Configuration;

/// <summary>
/// A share link: an address with an access code that opens a set of programs on a video site (the
/// one kind known: JW Stream's, https://stream.jw.org/XXXX-XXXX-XXXX-XXXX). The code is a
/// credential: it is kept in the settings' file only, never sent to a browser (the settings page
/// sees <see cref="Id"/> and the label), and never logged.
/// </summary>
public class ShareLink
{
    /// <summary>Gets or sets the link's id: derived from its code with the plugin's own key
    /// (<see cref="Sharing.ShareLinks.IdOf"/>), so it names the link without revealing it.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the link (or its bare code). Kept in the settings' file, never in the
    /// settings page's JSON.</summary>
    [JsonIgnore]
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets a new link from the settings page: replaces <see cref="Url"/> on save,
    /// never stored itself.</summary>
    [XmlIgnore]
    public string NewUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the label: the link's folder in the library; empty: "Link N".</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Gets or sets the best quality played and saved (the video's height, e.g. 720).</summary>
    public int MaxHeight { get; set; } = 720;
}
