// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Sharing;

/// <summary>
/// Keeps the share links' library (<see cref="ShareLinkService.SyncAsync"/>) every six hours, at
/// Jellyfin's start and when the links change, after adding the seed file's new links; its library (home videos: a folder per link) made
/// where missing, then Jellyfin's scan. Without links it does nothing.
/// </summary>
public partial class ShareLinkSyncTask : IScheduledTask
{
    private readonly ILibraryManager _library;
    private readonly IHttpClientFactory _http;
    private readonly IServerApplicationHost _host;
    private readonly ShareLinkService _links;
    private readonly ILogger<ShareLinkSyncTask> _logger;

    /// <summary>Initializes a new instance of the <see cref="ShareLinkSyncTask"/> class.</summary>
    /// <param name="library">Jellyfin's library manager.</param>
    /// <param name="http">Jellyfin's HTTP clients (for the pictures).</param>
    /// <param name="host">Jellyfin's server (its own address, for the play addresses).</param>
    /// <param name="links">The share links.</param>
    /// <param name="logger">The task's log.</param>
    public ShareLinkSyncTask(ILibraryManager library, IHttpClientFactory http, IServerApplicationHost host, ShareLinkService links, ILogger<ShareLinkSyncTask> logger)
    {
        _library = library;
        _http = http;
        _host = host;
        _links = links;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Sync the share links";

    /// <inheritdoc />
    public string Key => "StreamHubShareLinkSync";

    /// <inheritdoc />
    public string Description => "The programs StreamHub's share links open, in a library.";

    /// <inheritdoc />
    public string Category => "StreamHub";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("StreamHub is not loaded");

        // The seed file's new links first (each once: the settings page's edits and removals stay).
        var seedNotes = new List<string>();
        lock (Plugin.ConfigurationLock)
        {
            if (_links.SeedFromFile(plugin.Configuration, seedNotes))
            {
                plugin.SaveConfiguration();
            }
        }

        foreach (var note in seedNotes)
        {
            LogNote(note);
        }

        var config = plugin.Configuration;
        var root = ShareLinkService.Root(config);
        if (_links.Active(config).Count == 0 && !Directory.Exists(root))
        {
            return;
        }

        var report = await _links.SyncAsync(config, _host.GetApiUrlForLocalAccess(IPAddress.Loopback, false), _http.CreateClient(NamedClient.Default), cancellationToken).ConfigureAwait(false);
        foreach (var note in report.Notes)
        {
            LogNote(note);
        }

        LogReport(report.Links, report.Programs, report.Failed.Count, report.Expired.Count);
        foreach (var label in report.Expired)
        {
            LogExpired(label);
        }

        progress.Report(50);
        if (report.Links > 0)
        {
            await EnsureLibraryAsync(config, root).ConfigureAwait(false);
        }

        var scan = new Progress<double>(p => progress.Report(50 + (p * 0.5)));
        await _library.ValidateMediaLibrary(scan, cancellationToken).ConfigureAwait(false);
        if (report.Failed.Count > 0)
        {
            throw new InvalidOperationException($"Share links not read: {string.Join(", ", report.Failed)} (the settings page says why)");
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger };
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks };
    }

    private async Task EnsureLibraryAsync(PluginConfiguration config, string root)
    {
        Directory.CreateDirectory(root);
        var name = config.ShareLinksLibrary.Length > 0 ? config.ShareLinksLibrary : "Shared programs";
        if (_library.GetVirtualFolders().Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var options = new LibraryOptions
        {
            PathInfos = new[] { new MediaPathInfo(root) },
            EnableRealtimeMonitor = false,
            EnableChapterImageExtraction = false,
            ExtractChapterImagesDuringLibraryScan = false,
            EnableTrickplayImageExtraction = false,
            ExtractTrickplayImagesDuringLibraryScan = false,
            SaveLocalMetadata = false,
            PreferredMetadataLanguage = config.Language,
            MetadataCountryCode = config.Region,
        };
        await _library.AddVirtualFolder(name, CollectionTypeOptions.homevideos, options, refreshLibrary: false).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Share links: {Note}")]
    private partial void LogNote(string note);

    [LoggerMessage(Level = LogLevel.Information, Message = "Share links: {Links} links, {Programs} programs, {Failed} failed, {Expired} expired")]
    private partial void LogReport(int links, int programs, int failed, int expired);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Share link {Label} no longer logs in (expired or withdrawn): its programs left the library")]
    private partial void LogExpired(string label);
}
