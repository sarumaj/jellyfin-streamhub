// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Sharing;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>The share links: a program's play address, and for administrators their status, a
/// check of a link before it is saved and a sync now.</summary>
[ApiController]
[Route("StreamHub/Shared")]
public class SharedController : ControllerBase
{
    private readonly ShareLinkService _links;
    private readonly ITaskManager _tasks;

    /// <summary>Initializes a new instance of the <see cref="SharedController"/> class.</summary>
    /// <param name="links">The share links.</param>
    /// <param name="tasks">Jellyfin's scheduled tasks.</param>
    public SharedController(ShareLinkService links, ITaskManager tasks)
    {
        _links = links;
        _tasks = tasks;
    }

    /// <summary>A program's video: a redirect to its signed address. Without a sign-in (Jellyfin's
    /// ffmpeg and apps open it), so it opens only with the token of the plugin's own .strm file.</summary>
    /// <param name="link">The link's id.</param>
    /// <param name="program">The program's key.</param>
    /// <param name="t">The token.</param>
    /// <param name="save">1 for a download into the library: then the program must be one the site
    /// lets download, with saving on.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>302 to the video; 404 for anything else.</returns>
    [HttpGet("Play/{link}/{program}")]
    [HttpHead("Play/{link}/{program}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Play([FromRoute] string link, [FromRoute] string program, [FromQuery] string? t, [FromQuery] int save, CancellationToken cancellationToken)
    {
        if (!_links.Verify(link, program, t) || (save == 1 && !_links.MaySave(Config(), link, program)))
        {
            return NotFound();
        }

        Uri? signed;
        try
        {
            signed = await _links.SignedAsync(Config(), link, program, cancellationToken).ConfigureAwait(false);
        }
        catch (ShareLinkException)
        {
            return StatusCode(StatusCodes.Status502BadGateway);
        }

        if (signed is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        return Redirect(signed.ToString());
    }

    /// <summary>The links (without their codes) and how they fare.</summary>
    /// <returns>The status.</returns>
    [HttpGet("Status")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<SharedStatus> Status() => _links.Status(Config());

    /// <summary>Whether a link has the right form and its code logs in now.</summary>
    /// <param name="request">The link.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>{Ok, Error}.</returns>
    [HttpPost("Check")]
    [Authorize(Policy = "RequiresElevation")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<SharedCheck>> Check([FromBody] SharedCheckRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ShareLinks.CodeOf(request.Url) is not { } code)
        {
            return new SharedCheck { Error = "Not a share link: https://" + ShareLinks.Host + "/XXXX-XXXX-XXXX-XXXX." };
        }

        var link = new ActiveLink(ShareLinks.IdOf(_links.Key, code), code, "check", "check", 720);
        try
        {
            return await _links.Client.CheckAsync(link, cancellationToken).ConfigureAwait(false)
                ? new SharedCheck { Ok = true }
                : new SharedCheck { Error = "The code does not log in (expired, withdrawn or mistyped)." };
        }
        catch (ShareLinkException e)
        {
            return new SharedCheck { Error = ShareLinks.Mask(e.Message, code) };
        }
    }

    /// <summary>Starts the links' sync now, unless it runs already.</summary>
    /// <returns>No content.</returns>
    [HttpPost("Sync")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult Sync()
    {
        _tasks.QueueIfNotRunning<ShareLinkSyncTask>();
        return NoContent();
    }

    private static PluginConfiguration Config() => Plugin.Instance?.Configuration ?? new PluginConfiguration();
}

/// <summary>A link to check.</summary>
public class SharedCheckRequest
{
    /// <summary>Gets or sets the link (or its bare code).</summary>
    public string Url { get; set; } = string.Empty;
}

/// <summary>A link's check.</summary>
public class SharedCheck
{
    /// <summary>Gets or sets a value indicating whether it logs in.</summary>
    public bool Ok { get; set; }

    /// <summary>Gets or sets why not.</summary>
    public string Error { get; set; } = string.Empty;
}
