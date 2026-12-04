// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Catalog;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Feeds;

/// <summary>
/// Keeps the feeds' libraries, once a day (the dashboard's Scheduled Tasks run it at once too):
/// each feed's videos as .strm files with their metadata (<see cref="FeedSync"/>), its library
/// (home videos: the collections as folders) made where missing, then Jellyfin's scan. Without
/// feeds it does nothing. A feed that cannot be read keeps its folder as it was.
/// </summary>
public partial class FeedSyncTask : IScheduledTask
{
    private readonly ILibraryManager _library;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<FeedSyncTask> _logger;

    /// <summary>Initializes a new instance of the <see cref="FeedSyncTask"/> class.</summary>
    /// <param name="library">Jellyfin's library manager.</param>
    /// <param name="http">Jellyfin's HTTP clients.</param>
    /// <param name="logger">The task's log.</param>
    public FeedSyncTask(ILibraryManager library, IHttpClientFactory http, ILogger<FeedSyncTask> logger)
    {
        _library = library;
        _http = http;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Sync the feeds";

    /// <inheritdoc />
    public string Key => "StreamHubFeedSync";

    /// <inheritdoc />
    public string Description => "The videos of StreamHub's feeds, each feed in a library of its own.";

    /// <inheritdoc />
    public string Category => "StreamHub";

    /// <summary>A feed's folder: below the catalog's, feeds/&lt;key&gt;.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="feed">The feed.</param>
    /// <returns>The folder.</returns>
    public static string Root(PluginConfiguration config, Feed feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return Path.Combine(CatalogSyncTask.Root(config), "feeds", FeedSync.Clean(feed.Key));
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var config = (Plugin.Instance ?? throw new InvalidOperationException("StreamHub is not loaded")).Configuration;
        var feeds = config.Feeds.Where(f => FeedSync.Clean(f.Key).Length > 0 && f.Library.Length > 0 && f.Source.Length > 0).ToList();
        if (feeds.Count == 0)
        {
            return;
        }

        var client = _http.CreateClient(NamedClient.Default);
        var failed = new List<string>();
        for (var i = 0; i < feeds.Count; i++)
        {
            var feed = feeds[i];
            var root = Root(config, feed);
            try
            {
                var document = await FeedSync.ReadAsync(client, feed, cancellationToken).ConfigureAwait(false);
                var report = await new FeedSync(client, root).RunAsync(document, cancellationToken).ConfigureAwait(false);
                foreach (var note in report.Notes)
                {
                    LogNote(feed.Key, note);
                }

                LogReport(feed.Key, report.Items, report.Written, report.Removed);
                await EnsureLibraryAsync(config, feed, root).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or HttpRequestException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                LogFailed(feed.Key, e.Message);
                failed.Add(feed.Key);
            }

            progress.Report(50.0 * (i + 1) / feeds.Count);
        }

        var scan = new Progress<double>(p => progress.Report(50 + (p * 0.5)));
        await _library.ValidateMediaLibrary(scan, cancellationToken).ConfigureAwait(false);
        if (failed.Count > 0)
        {
            throw new InvalidOperationException($"Feeds not read: {string.Join(", ", failed)} (the log says why)");
        }
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(5).Ticks };
    }

    private async Task EnsureLibraryAsync(PluginConfiguration config, Feed feed, string root)
    {
        if (_library.GetVirtualFolders().Any(f => string.Equals(f.Name, feed.Library, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // Home videos: the feed's collections show as folders, its NFOs give the metadata; the videos
        // are elsewhere (their addresses), so nothing to extract, and the task scans after its runs.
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
        await _library.AddVirtualFolder(feed.Library, CollectionTypeOptions.homevideos, options, refreshLibrary: false).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Feed {Feed}: {Note}")]
    private partial void LogNote(string feed, string note);

    [LoggerMessage(Level = LogLevel.Information, Message = "Feed {Feed}: {Items} videos, {Written} written, {Removed} removed")]
    private partial void LogReport(string feed, int items, int written, int removed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Feed {Feed} not read: {Error}")]
    private partial void LogFailed(string feed, string error);
}
