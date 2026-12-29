// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;

#pragma warning disable CA2227 // kept as JSON in the plugin's data folder

namespace Jellyfin.Plugin.StreamHub.Sharing;

/// <summary>A failure of a share link's site (the message masked: no code in it).</summary>
public class ShareLinkException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ShareLinkException"/> class.</summary>
    public ShareLinkException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ShareLinkException"/> class.</summary>
    /// <param name="message">What failed (masked).</param>
    public ShareLinkException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ShareLinkException"/> class.</summary>
    /// <param name="message">What failed (masked).</param>
    /// <param name="inner">Why (its message is not used: it may hold an address).</param>
    public ShareLinkException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>The link's code no longer logs in: expired or withdrawn.</summary>
public class ShareLinkExpiredException : ShareLinkException
{
    /// <summary>Initializes a new instance of the <see cref="ShareLinkExpiredException"/> class.</summary>
    public ShareLinkExpiredException()
        : base("The link no longer logs in (expired or withdrawn).")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ShareLinkExpiredException"/> class.</summary>
    /// <param name="message">What failed.</param>
    public ShareLinkExpiredException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ShareLinkExpiredException"/> class.</summary>
    /// <param name="message">What failed.</param>
    /// <param name="inner">Why.</param>
    public ShareLinkExpiredException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>A program a share link opens.</summary>
public class SharedProgram
{
    /// <summary>Gets or sets its key (the site's id of it).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets its title, built from its metadata.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets its description (and its chapters).</summary>
    public string Overview { get; set; } = string.Empty;

    /// <summary>Gets or sets the folder it is in below the link's (a group of a link that opens several); empty: none.</summary>
    public string Collection { get; set; } = string.Empty;

    /// <summary>Gets or sets its date.</summary>
    public DateOnly? Date { get; set; }

    /// <summary>Gets or sets its length in seconds, 0 if unknown.</summary>
    public int Seconds { get; set; }

    /// <summary>Gets or sets its picture's address; empty: none.</summary>
    public string Image { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the site allows downloading it.</summary>
    public bool CanDownload { get; set; }

    /// <summary>Gets or sets its MP4 files, best first.</summary>
    public List<SharedVideo> Videos { get; set; } = new();

    /// <summary>Gets or sets its subtitles, if the site offers any.</summary>
    public List<SharedSubtitle> Subtitles { get; set; } = new();

    /// <summary>The best video at most that high (else the smallest).</summary>
    /// <param name="maxHeight">The height allowed.</param>
    /// <returns>The video, or null if it has none.</returns>
    public SharedVideo? Best(int maxHeight)
    {
        SharedVideo? best = null;
        SharedVideo? smallest = null;
        foreach (var video in Videos)
        {
            if (video.Height <= maxHeight && (best is null || video.Height > best.Height))
            {
                best = video;
            }

            if (smallest is null || video.Height < smallest.Height)
            {
                smallest = video;
            }
        }

        return best ?? smallest;
    }
}

/// <summary>An MP4 file of a program: its height and what the site wants to sign it.</summary>
public class SharedVideo
{
    /// <summary>Gets or sets its height (720, 540, …).</summary>
    public int Height { get; set; }

    /// <summary>Gets or sets the site's entry of it (JSON), sent back to sign it.</summary>
    public string Entry { get; set; } = string.Empty;
}

/// <summary>A subtitle of a program.</summary>
public class SharedSubtitle
{
    /// <summary>Gets or sets its language code.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets its address (signed before it is fetched if it is the site's media).</summary>
    public string Url { get; set; } = string.Empty;
}

/// <summary>What a link opened at its last sync (kept: the saves and plays look programs up here).</summary>
public class SharedListing
{
    /// <summary>Gets or sets when it was read.</summary>
    public DateTime ReadUtc { get; set; }

    /// <summary>Gets or sets the programs.</summary>
    public List<SharedProgram> Programs { get; set; } = new();
}

/// <summary>A link's state, for the settings page.</summary>
public class ShareLinkState
{
    /// <summary>Gets or sets when it was last checked.</summary>
    public DateTime? CheckedUtc { get; set; }

    /// <summary>Gets or sets when it last worked.</summary>
    public DateTime? WorkedUtc { get; set; }

    /// <summary>Gets or sets since when it fails (null: it works).</summary>
    public DateTime? FailingSinceUtc { get; set; }

    /// <summary>Gets or sets a value indicating whether its code no longer logs in.</summary>
    public bool Expired { get; set; }

    /// <summary>Gets or sets the last error (masked).</summary>
    public string Error { get; set; } = string.Empty;

    /// <summary>Gets or sets how many programs it opened last.</summary>
    public int Programs { get; set; }
}
