// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Catalog;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>"Play on TV": a catalog title opened in its provider's app on a TV, through tv-bridge.</summary>
[ApiController]
[Route("StreamHub/Tv")]
[Authorize]
public class TvController : ControllerBase
{
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IHttpClientFactory _http;

    /// <summary>Initializes a new instance of the <see cref="TvController"/> class.</summary>
    /// <param name="library">Jellyfin's library.</param>
    /// <param name="users">Jellyfin's users.</param>
    /// <param name="http">Jellyfin's HTTP clients.</param>
    public TvController(ILibraryManager library, IUserManager users, IHttpClientFactory http)
    {
        _library = library;
        _users = users;
        _http = http;
    }

    /// <summary>What a TV of a kind opens for a catalog title: its page (the app as the fallback) or the app.</summary>
    /// <param name="item">The title.</param>
    /// <param name="provider">Its provider.</param>
    /// <param name="kind">android or apple.</param>
    /// <returns>The link and the app, either may be empty.</returns>
    public static (string Link, string App) Target(BaseItem item, Provider provider, string kind)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(provider);
        var app = kind == "apple" ? provider.AppleTvApp : provider.AndroidTvApp;
        var template = item is MediaBrowser.Controller.Entities.Movies.Movie ? provider.MovieUrl : provider.SeriesUrl;
        var link = provider.TvLinks
            && template.Length > 0
            && item.ProviderIds.TryGetValue(StreamHubController.ProviderTitleIdKey, out var id)
            && id.Length > 0
                ? template.Replace("{id}", Uri.EscapeDataString(id), StringComparison.Ordinal)
                : string.Empty;
        return (link, app);
    }

    /// <summary>Opens a catalog title on a TV.</summary>
    /// <param name="request">The TV and the title.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>{Mode: link or app}; 409 not paired, 504 the TV does not answer, 502 it refused.</returns>
    [HttpPost("Play")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public async Task<ActionResult> Play([FromBody] PlayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var tv = config.Tvs.FirstOrDefault(t => t.Name == request.Tv);
        if (config.TvBridgeUrl.Length == 0 || tv is null)
        {
            return NotFound("No such TV.");
        }

        var item = _library.GetItemById(request.Item);
        var user = User.FindFirst("Jellyfin-UserId")?.Value is { } userId && Guid.TryParse(userId, out var guid)
            ? _users.GetUserById(guid)
            : null;
        if (item is null || user is null || !item.IsVisible(user))
        {
            return NotFound("No such title.");
        }

        var provider = item.ProviderIds.TryGetValue(StreamHubController.ProviderIdKey, out var key)
            ? config.Providers.FirstOrDefault(p => p.Key == key)
            : null;
        if (provider is null)
        {
            return Conflict("Not a catalog title.");
        }

        if (item.Tags.Contains(CatalogLibrary.TagEnded))
        {
            return StatusCode(StatusCodes.Status410Gone, "No longer offered.");
        }

        var (link, app) = Target(item, provider, tv.Kind);
        if (link.Length == 0 && app.Length == 0)
        {
            return Conflict(string.Create(CultureInfo.InvariantCulture, $"{provider.Name} has no app for {tv.Kind}."));
        }

        var client = _http.CreateClient(NamedClient.Default);
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(config.TvBridgeUrl.TrimEnd('/') + "/"), "launch"))
        {
            Content = JsonContent.Create(new { tv = tv.Name, link, app }),
        };
        message.Headers.Add("X-TV-Bridge-Token", config.TvBridgeToken);
        try
        {
            using var response = await client.SendAsync(message, cancellationToken).ConfigureAwait(false);
            var answer = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            // tv-bridge's own answer ({mode} or {error}) for what the TV did; a refusal of tv-bridge
            // itself (a wrong key, an unknown TV) as 502.
            return response.StatusCode switch
            {
                HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.GatewayTimeout or HttpStatusCode.BadGateway
                    => new ContentResult { Content = answer, ContentType = "application/json", StatusCode = (int)response.StatusCode },
                _ => StatusCode(StatusCodes.Status502BadGateway, "tv-bridge: HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)),
            };
        }
        catch (HttpRequestException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "tv-bridge does not answer.");
        }
    }
}

/// <summary>The body of a "Play on TV".</summary>
public class PlayRequest
{
    /// <summary>Gets or sets the TV's name.</summary>
    public string Tv { get; set; } = string.Empty;

    /// <summary>Gets or sets the title's item id.</summary>
    public Guid Item { get; set; }
}
