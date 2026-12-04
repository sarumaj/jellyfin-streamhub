// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Catalog;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Mediathek;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>Saving from the Mediathek: a Mediathek title's videos, and a chosen one into the library.</summary>
[ApiController]
[Route("StreamHub/Mediathek")]
[Authorize]
public class MediathekController : CatalogTitleController
{
    // The videos the searches found, by id: a save names one, never an address.
    private static readonly ConcurrentDictionary<string, MediathekEntry> Found = new();

    private readonly IHttpClientFactory _http;
    private readonly MediathekDownloads _queue;

    /// <summary>Initializes a new instance of the <see cref="MediathekController"/> class.</summary>
    /// <param name="library">Jellyfin's library.</param>
    /// <param name="users">Jellyfin's users.</param>
    /// <param name="http">Jellyfin's HTTP clients.</param>
    /// <param name="queue">The downloads.</param>
    public MediathekController(ILibraryManager library, IUserManager users, IHttpClientFactory http, MediathekDownloads queue)
        : base(library, users)
    {
        _http = http;
        _queue = queue;
    }

    /// <summary>The videos of a Mediathek title in the Mediathek now.</summary>
    /// <param name="request">The title.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>{results: [{id, topic, title, aired, minutes}]}.</returns>
    [HttpPost("Search")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<SearchAnswer>> Search([FromBody] TitleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var (item, provider, error) = CatalogTitle(request.Item, config);
        if (error is not null || item is null || provider is null)
        {
            return error ?? NotFound();
        }

        if (!config.MediathekSaving || provider.Mediathek.Length == 0)
        {
            return Conflict("Not a Mediathek title.");
        }

        // The Mediathek knows a title by its German name: the original title (a German production's)
        // first, Jellyfin's name (in its metadata language) if that finds nothing.
        var title = item is Episode episode ? (BaseItem?)episode.Series ?? item : item is Season season ? (BaseItem?)season.Series ?? item : item;
        var names = new[] { title.OriginalTitle, title.Name }
            .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        try
        {
            var api = config.MediathekApiUrl.Length > 0 ? new Uri(config.MediathekApiUrl) : null;
            var client = new MediathekClient(_http.CreateClient(NamedClient.Default), api);
            var results = new List<MediathekEntry>();
            foreach (var name in names)
            {
                results = await client.SearchAsync(name!, provider.Mediathek, cancellationToken).ConfigureAwait(false);
                if (results.Count > 0)
                {
                    break;
                }
            }

            foreach (var entry in results)
            {
                Found[entry.Id] = entry;
            }

            return new SearchAnswer { Results = results };
        }
        catch (Exception e) when (e is CatalogException or HttpRequestException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "MediathekViewWeb does not answer.");
        }
    }

    /// <summary>Puts a video of a search into the download queue.</summary>
    /// <param name="request">The title and the video's id.</param>
    /// <returns>202.</returns>
    [HttpPost("Save")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public ActionResult Save([FromBody] SaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var (item, provider, error) = CatalogTitle(request.Item, config);
        if (error is not null || item is null || provider is null)
        {
            return error ?? NotFound();
        }

        if (!config.MediathekSaving || !Found.TryGetValue(request.Id, out var entry))
        {
            return NotFound("Search again.");
        }

        var series = item is Series or Season or Episode;
        _queue.Enqueue(new MediathekJob
        {
            Id = entry.Id,
            Kind = series ? "series" : "film",
            Name = NameOf(item),
            Year = item.ProductionYear ?? 0,
            EpisodeTitle = entry.Title,
            Aired = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(entry.Aired).UtcDateTime),
            Video = entry.Video,
            Subtitle = entry.Subtitle,
        });
        return Accepted(new { queued = true });
    }

    // A saved video's folder: the series' or film's original title (the Mediathek's, German), else its name.
    private static string NameOf(BaseItem item)
    {
        var title = item switch
        {
            Episode e => (BaseItem?)e.Series ?? item,
            Season s => (BaseItem?)s.Series ?? item,
            _ => item,
        };
        return string.IsNullOrWhiteSpace(title.OriginalTitle) ? title.Name : title.OriginalTitle;
    }
}

/// <summary>A request about a title.</summary>
public class TitleRequest
{
    /// <summary>Gets or sets the title's item id.</summary>
    public Guid Item { get; set; }
}

/// <summary>A save: the title and the video's id.</summary>
public class SaveRequest : TitleRequest
{
    /// <summary>Gets or sets the video's id (from a search).</summary>
    public string Id { get; set; } = string.Empty;
}

/// <summary>A search's answer.</summary>
public class SearchAnswer
{
    /// <summary>Gets or sets the videos.</summary>
    [JsonPropertyName("results")]
#pragma warning disable CA2227 // a JSON answer
    public List<MediathekEntry> Results { get; set; } = new();
#pragma warning restore CA2227
}
