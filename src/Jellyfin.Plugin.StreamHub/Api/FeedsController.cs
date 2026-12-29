// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Feeds;
using Jellyfin.Plugin.StreamHub.Mediathek;
using Jellyfin.Plugin.StreamHub.Sharing;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>Saving a feed's video or a share link's program into the library: whether it is one, and its download.</summary>
[ApiController]
[Route("StreamHub/Feeds")]
[Authorize]
public class FeedsController : ControllerBase
{
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly MediathekDownloads _queue;
    private readonly ShareLinkService _links;

    /// <summary>Initializes a new instance of the <see cref="FeedsController"/> class.</summary>
    /// <param name="library">Jellyfin's library.</param>
    /// <param name="users">Jellyfin's users.</param>
    /// <param name="queue">The downloads.</param>
    /// <param name="links">The share links.</param>
    public FeedsController(ILibraryManager library, IUserManager users, MediathekDownloads queue, ShareLinkService links)
    {
        _library = library;
        _users = users;
        _queue = queue;
        _links = links;
    }

    /// <summary>Whether the item is a feed's video or a share link's program one may save, and
    /// whether it is saved or waits.</summary>
    /// <param name="request">The item.</param>
    /// <returns>{saved, queued}; 404 for anything else, or with saving off.</returns>
    [HttpPost("State")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<FeedSaveState> State([FromBody] TitleRequest request)
    {
        var (job, error) = JobOf(request);
        if (job is null)
        {
            return error!;
        }

        return new FeedSaveState { Saved = System.IO.File.Exists(job.Target), Queued = _queue.Queued(job.Id) };
    }

    /// <summary>Puts the video into the download queue (once; a saved one stays as it is).</summary>
    /// <param name="request">The item.</param>
    /// <returns>202 queued, 200 saved already.</returns>
    [HttpPost("Save")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult Save([FromBody] TitleRequest request)
    {
        var (job, error) = JobOf(request);
        if (job is null)
        {
            return error!;
        }

        if (System.IO.File.Exists(job.Target))
        {
            return Ok(new { saved = true });
        }

        _queue.Enqueue(job);
        return Accepted(new { queued = true });
    }

    private (MediathekJob? Job, ActionResult? Error) JobOf(TitleRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.FeedSaving && !config.ShareLinkSaving)
        {
            return (null, NotFound("Saving is off."));
        }

        var item = _library.GetItemById(request.Item);
        var user = User.FindFirst("Jellyfin-UserId")?.Value is { } userId && Guid.TryParse(userId, out var guid)
            ? _users.GetUserById(guid)
            : null;
        if (item is null || user is null || !item.IsVisible(user))
        {
            return (null, NotFound("No such video."));
        }

        if (config.FeedSaving && FeedSaves.Of(config, item.Path) is { } save)
        {
            return (new MediathekJob
            {
                Id = "feed:" + request.Item.ToString("N"),
                Kind = "feed",
                Name = Path.GetFileNameWithoutExtension(save.Target),
                Video = save.Video.ToString(),
                Target = save.Target,
                Copies = save.Copies.ToList(),
                Library = config.FeedSaveLibrary.Length > 0 ? config.FeedSaveLibrary : "Saved videos",
                LibraryFolder = FeedSaves.Root(config),
            }, null);
        }

        // A share link's program, for those Jellyfin lets download, while its link works and the
        // site allows downloading it. The job
        // fetches the plugin's play address, which leads to a freshly signed one.
        if (config.ShareLinkSaving && user.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.EnableContentDownloading)
            && _links.SaveOf(config, item.Path) is { } shared)
        {
            return (new MediathekJob
            {
                Id = "shared:" + shared.Link.Id + ":" + shared.Program.Key,
                Kind = "feed",
                Name = Path.GetFileNameWithoutExtension(shared.Target),
                Video = shared.Video.ToString(),
                Target = shared.Target,
                Copies = shared.Copies.ToList(),
                Library = config.ShareLinkSaveLibrary.Length > 0 ? config.ShareLinkSaveLibrary : "Saved shared programs",
                LibraryFolder = ShareLinkService.SaveRoot(config),
            }, null);
        }

        return (null, NotFound("Not a video one may save."));
    }
}

/// <summary>A feed video's saving.</summary>
public class FeedSaveState
{
    /// <summary>Gets or sets a value indicating whether its copy is in the library.</summary>
    public bool Saved { get; set; }

    /// <summary>Gets or sets a value indicating whether it waits in the download queue.</summary>
    public bool Queued { get; set; }
}
