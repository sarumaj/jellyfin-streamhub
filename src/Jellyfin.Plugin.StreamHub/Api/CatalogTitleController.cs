// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>A controller of catalog titles: the title of a request, if the caller sees it, and its provider.</summary>
public abstract class CatalogTitleController : ControllerBase
{
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;

    /// <summary>Initializes a new instance of the <see cref="CatalogTitleController"/> class.</summary>
    /// <param name="library">Jellyfin's library.</param>
    /// <param name="users">Jellyfin's users.</param>
    protected CatalogTitleController(ILibraryManager library, IUserManager users)
    {
        _library = library;
        _users = users;
    }

    /// <summary>The catalog title the caller asks about, with its provider; else the error to answer.</summary>
    /// <param name="itemId">The item's id.</param>
    /// <param name="config">The settings.</param>
    /// <returns>The title and provider, or an error.</returns>
    protected (BaseItem? Item, Provider? Provider, ActionResult? Error) CatalogTitle(Guid itemId, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var item = VisibleItem(itemId);
        if (item is null)
        {
            return (null, null, NotFound("No such title."));
        }

        var provider = item.ProviderIds.TryGetValue(StreamHubController.ProviderIdKey, out var key)
            ? config.Providers.FirstOrDefault(p => p.Key == key)
            : null;
        return provider is null ? (null, null, Conflict("Not a catalog title.")) : (item, provider, null);
    }

    /// <summary>The caller's user id (the session's).</summary>
    /// <returns>It, or null without one.</returns>
    protected Guid? CallerId()
        => User.FindFirst("Jellyfin-UserId")?.Value is { } userId && Guid.TryParse(userId, out var guid) ? guid : null;

    /// <summary>An item, if the caller sees it.</summary>
    /// <param name="itemId">The item's id.</param>
    /// <returns>It, or null.</returns>
    protected BaseItem? VisibleItem(Guid itemId)
    {
        var item = _library.GetItemById(itemId);
        var user = CallerId() is { } id ? _users.GetUserById(id) : null;
        return item is null || user is null || !item.IsVisible(user) ? null : item;
    }
}
