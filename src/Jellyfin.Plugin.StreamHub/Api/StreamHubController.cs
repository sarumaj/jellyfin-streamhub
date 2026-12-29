// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Mime;
using Jellyfin.Plugin.StreamHub.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>The web script's endpoints: the script itself and the settings it reads.</summary>
[ApiController]
[Route("StreamHub")]
public class StreamHubController : ControllerBase
{
    private readonly Sharing.ShareLinkService _links;

    /// <summary>Initializes a new instance of the <see cref="StreamHubController"/> class.</summary>
    /// <param name="links">The share links (whether any are in use).</param>
    public StreamHubController(Sharing.ShareLinkService links)
    {
        _links = links;
    }

    /// <summary>The provider id of a catalog title: its provider's key.</summary>
    public const string ProviderIdKey = "StreamHub";

    /// <summary>The provider id of a catalog title: the provider's own id of it (for its link).</summary>
    public const string ProviderTitleIdKey = "StreamHubId";

    /// <summary>The script the web client's page loads (no sign-in: the page loads it before one).</summary>
    /// <returns>The script.</returns>
    [HttpGet("script.js")]
    [AllowAnonymous]
    [Produces("application/javascript")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult Script()
    {
        var stream = typeof(StreamHubController).Assembly
            .GetManifestResourceStream("Jellyfin.Plugin.StreamHub.Web.streamhub.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return File(stream, "application/javascript; charset=utf-8");
    }

    /// <summary>What the script needs: the providers' names and links, the TVs, the Mediathek.</summary>
    /// <returns>The settings.</returns>
    [HttpGet("Settings")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<ScriptSettings> Settings()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        return ScriptSettings.From(config, _links.Active(config).Count > 0);
    }
}
