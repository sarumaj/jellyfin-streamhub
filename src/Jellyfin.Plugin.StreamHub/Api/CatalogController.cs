// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using Jellyfin.Plugin.StreamHub.Catalog;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>The catalog's sync for the settings page: its state and runs, and a run on demand. Administrators only.</summary>
[ApiController]
[Route("StreamHub/Catalog")]
[Authorize(Policy = "RequiresElevation")]
public class CatalogController : ControllerBase
{
    private readonly ITaskManager _tasks;

    /// <summary>Initializes a new instance of the <see cref="CatalogController"/> class.</summary>
    /// <param name="tasks">Jellyfin's scheduled tasks.</param>
    public CatalogController(ITaskManager tasks)
    {
        _tasks = tasks;
    }

    /// <summary>The sync's state now, its last runs and what the catalog holds.</summary>
    /// <returns>The status.</returns>
    [HttpGet("Status")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<CatalogStatus> Status()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var worker = Worker();
        var state = CatalogStateStore.Load(CatalogStateStore.StatePath());
        return CatalogStatus.Of(
            worker?.State.ToString() ?? "Idle",
            worker?.State == TaskState.Running ? worker.CurrentProgress : null,
            config,
            state,
            CatalogRuns.Load(CatalogRuns.HistoryPath()));
    }

    /// <summary>Starts the sync now, unless it runs already.</summary>
    /// <returns>No content.</returns>
    [HttpPost("Sync")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult Sync()
    {
        _tasks.QueueIfNotRunning<CatalogSyncTask>();
        return NoContent();
    }

    private IScheduledTaskWorker? Worker()
        => _tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask is CatalogSyncTask);
}

/// <summary>What the settings page shows of the sync.</summary>
public class CatalogStatus
{
    /// <summary>Gets or sets the task's state: Idle, Running or Cancelling.</summary>
    public string State { get; set; } = "Idle";

    /// <summary>Gets or sets the running task's progress (0 to 100), null when idle.</summary>
    public double? Progress { get; set; }

    /// <summary>Gets or sets a value indicating whether a TMDB key is set (the key itself is never sent).</summary>
    public bool HasKey { get; set; }

    /// <summary>Gets or sets the titles the catalog holds.</summary>
    public int Titles { get; set; }

    /// <summary>Gets or sets the titles no provider offers any more, kept for the grace days.</summary>
    public int Ending { get; set; }

    /// <summary>Gets or sets the titles per provider, in the settings' order (name, count).</summary>
    public List<ProviderCount> Providers { get; set; } = new();

    /// <summary>Gets or sets the last runs, the newest first.</summary>
    public List<CatalogRun> Runs { get; set; } = new();

    /// <summary>The status from the task's state, the settings, the catalog's state and the runs.</summary>
    /// <param name="state">The task's state.</param>
    /// <param name="progress">Its progress while running.</param>
    /// <param name="config">The settings.</param>
    /// <param name="catalog">The catalog's state.</param>
    /// <param name="runs">The runs.</param>
    /// <returns>The status.</returns>
    public static CatalogStatus Of(string state, double? progress, PluginConfiguration config, CatalogState catalog, List<CatalogRun> runs)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(catalog);
        var counts = catalog.Titles.Values.GroupBy(t => t.Provider).ToDictionary(g => g.Key, g => g.Count());
        return new CatalogStatus
        {
            State = state,
            Progress = progress,
            HasKey = config.TmdbApiKey.Length > 0,
            Titles = catalog.Titles.Count,
            Ending = catalog.Titles.Values.Count(t => t.Ended is not null),
            Providers = config.Providers
                .Select(p => new ProviderCount { Name = p.Name.Length > 0 ? p.Name : p.Key, Count = counts.GetValueOrDefault(p.Key) })
                .ToList(),
            Runs = runs,
        };
    }
}

/// <summary>A provider's titles in the catalog.</summary>
public class ProviderCount
{
    /// <summary>Gets or sets the provider's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets its titles.</summary>
    public int Count { get; set; }
}
