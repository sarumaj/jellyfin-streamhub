// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>
/// Keeps the streaming catalog, once a day (the dashboard's Scheduled Tasks run it at once too):
/// the titles the providers offer, their placeholders, the libraries, and the items' marks.
/// Without a TMDB key it does nothing.
/// </summary>
public partial class CatalogSyncTask : IScheduledTask
{
    private readonly ILibraryManager _library;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<CatalogSyncTask> _logger;

    /// <summary>Initializes a new instance of the <see cref="CatalogSyncTask"/> class.</summary>
    /// <param name="library">Jellyfin's library manager.</param>
    /// <param name="http">Jellyfin's HTTP clients.</param>
    /// <param name="logger">The task's log.</param>
    public CatalogSyncTask(ILibraryManager library, IHttpClientFactory http, ILogger<CatalogSyncTask> logger)
    {
        _library = library;
        _http = http;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Sync the streaming catalog";

    /// <inheritdoc />
    public string Key => "StreamHubCatalogSync";

    /// <inheritdoc />
    public string Description => "The titles the streaming providers offer now (TMDB, JustWatch, Wikidata), as placeholders.";

    /// <inheritdoc />
    public string Category => "StreamHub";

    /// <summary>The catalog's folder: the settings', else the plugin's data folder.</summary>
    /// <param name="config">The settings.</param>
    /// <returns>The folder.</returns>
    public static string Root(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.CatalogPath.Length > 0
            ? config.CatalogPath
            : Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "catalog");
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("StreamHub is not loaded");
        var config = plugin.Configuration;
        var run = new CatalogRun { StartedUtc = DateTime.UtcNow };
        try
        {
            if (config.TmdbApiKey.Length == 0)
            {
                LogNoKey();
                run.Outcome = "skipped";
                run.Error = "No TMDB API key in the settings.";
                return;
            }

            var report = await SyncAsync(config, progress, cancellationToken).ConfigureAwait(false);
            run.Outcome = "succeeded";
            run.Titles = report.Titles;
            run.Written = report.Written;
            run.Ended = report.Ended;
            run.Removed = report.Removed;
            run.Updated = report.Updated;
            run.Notes = report.Messages;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            run.Outcome = "cancelled";
            throw;
        }
        catch (Exception e)
        {
            run.Outcome = "failed";
            run.Error = CatalogRuns.Redact(e.Message, config.TmdbApiKey);
            throw;
        }
        finally
        {
            run.FinishedUtc = DateTime.UtcNow;
            CatalogRuns.Record(CatalogRuns.HistoryPath(), run);
        }
    }

    private async Task<CatalogReport> SyncAsync(PluginConfiguration config, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var root = Root(config);
        var statePath = CatalogStateStore.StatePath();
        var state = CatalogStateStore.Load(statePath);
        var client = _http.CreateClient(NamedClient.Default);
        var sync = new CatalogSync(
            new TmdbClient(client, config.TmdbApiKey, config.TmdbApiUrl.Length > 0 ? new Uri(config.TmdbApiUrl) : null),
            new WikidataClient(client, config.WikidataUrl.Length > 0 ? new Uri(config.WikidataUrl) : null),
            config,
            root,
            DateOnly.FromDateTime(DateTime.Now));
        progress.Report(5);
        var report = await sync.RunAsync(state, cancellationToken).ConfigureAwait(false);
        CatalogStateStore.Save(statePath, state);
        progress.Report(40);
        var library = new CatalogLibrary(_library);
        await library.EnsureLibrariesAsync(config, root).ConfigureAwait(false);
        var scan = new Progress<double>(p => progress.Report(40 + (p * 0.55)));
        report.Updated = await library.MarkAsync(state, root, scan, cancellationToken).ConfigureAwait(false);
        foreach (var message in report.Messages)
        {
            LogNote(message);
        }

        LogReport(report.Titles, report.Written, report.Ended, config.GraceDays, report.Removed, report.Updated);
        progress.Report(100);
        return report;
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4.5).Ticks };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "No TMDB API key in StreamHub's settings: no catalog")]
    private partial void LogNoKey();

    [LoggerMessage(Level = LogLevel.Information, Message = "{Note}")]
    private partial void LogNote(string note);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "{Titles} titles on the providers; {Written} folders written, {Ended} ended (kept for {Grace} days), {Removed} removed, {Updated} items marked")]
    private partial void LogReport(int titles, int written, int ended, int grace, int removed, int updated);
}
