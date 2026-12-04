// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.StreamHub.Api;
using Jellyfin.Plugin.StreamHub.Catalog;
using Jellyfin.Plugin.StreamHub.Configuration;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

/// <summary>The sync's runs as the settings page reads them, and the status it shows.</summary>
public sealed class CatalogStatusTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "streamhub-runs-" + Guid.NewGuid().ToString("N"));

    private string History => Path.Combine(_root, "catalog-runs.json");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void NoFileIsNoRuns()
    {
        Assert.Empty(CatalogRuns.Load(History));
    }

    [Fact]
    public void RunsAreKeptNewestFirstUpToTheLimit()
    {
        for (var i = 0; i < CatalogRuns.Kept + 3; i++)
        {
            CatalogRuns.Record(History, new CatalogRun { Outcome = "succeeded", Titles = i, Notes = { $"note {i}" } });
        }

        var runs = CatalogRuns.Load(History);
        Assert.Equal(CatalogRuns.Kept, runs.Count);
        Assert.Equal(CatalogRuns.Kept + 2, runs[0].Titles);
        Assert.Equal(3, runs[^1].Titles);
        Assert.Equal(new[] { $"note {CatalogRuns.Kept + 2}" }, runs[0].Notes);
    }

    [Fact]
    public void AnUnreadableFileIsNoRunsAndIsReplacedByTheNext()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(History, "{ not json");
        Assert.Empty(CatalogRuns.Load(History));
        CatalogRuns.Record(History, new CatalogRun { Outcome = "failed", Error = "boom" });
        Assert.Equal("boom", Assert.Single(CatalogRuns.Load(History)).Error);
    }

    [Fact]
    public void AnErrorLosesTheKey()
    {
        Assert.Equal("401 for *** at TMDB", CatalogRuns.Redact("401 for k3y at TMDB", "k3y"));
        Assert.Equal("no key", CatalogRuns.Redact("no key", string.Empty));
    }

    [Fact]
    public void TheStatusCountsTheTitlesPerProviderInTheSettingsOrder()
    {
        var config = new PluginConfiguration { TmdbApiKey = "secret" };
        config.Providers.AddRange(new[]
        {
            new Provider { Key = "n", Name = "Netflix" },
            new Provider { Key = "d", Name = string.Empty },
        });
        var catalog = new CatalogState();
        catalog.Titles["movie:1"] = new TitleState { Provider = "d" };
        catalog.Titles["movie:2"] = new TitleState { Provider = "d", Ended = new DateOnly(2026, 12, 1) };
        catalog.Titles["tv:3"] = new TitleState { Provider = "gone" };
        var runs = new List<CatalogRun> { new() { Outcome = "succeeded" } };

        var status = CatalogStatus.Of("Running", 42, config, catalog, runs);

        Assert.Equal(("Running", 42.0), (status.State, status.Progress!.Value));
        Assert.True(status.HasKey);
        Assert.Equal((3, 1), (status.Titles, status.Ending));
        Assert.Equal(new[] { ("Netflix", 0), ("d", 2) }, status.Providers.Select(p => (p.Name, p.Count)));
        Assert.Same(runs, status.Runs);
    }

    [Fact]
    public void TheStatusNeverCarriesTheKey()
    {
        var status = CatalogStatus.Of("Idle", null, new PluginConfiguration { TmdbApiKey = "secret" }, new CatalogState(), new List<CatalogRun>());
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(status), StringComparison.Ordinal);
    }
}
