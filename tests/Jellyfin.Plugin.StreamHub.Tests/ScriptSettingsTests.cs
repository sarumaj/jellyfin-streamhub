// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using Jellyfin.Plugin.StreamHub.Api;
using Jellyfin.Plugin.StreamHub.Configuration;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class ScriptSettingsTests
{
    [Fact]
    public void ScriptSettingsExposesSafeFieldsAndNeverLeaksSecrets()
    {
        var config = new PluginConfiguration
        {
            TmdbApiKey = "secret-tmdb-key-123",
            TvBridgeUrl = "http://127.0.0.1:8787",
            TvBridgeToken = "secret-bridge-token-456",
            MediathekSaving = true,
            FeedSaving = true,
        };
        config.Providers.Add(new Provider
        {
            Key = "ard",
            Name = "ARD Mediathek",
            MovieUrl = "https://www.ardmediathek.de/video/{id}",
            SeriesUrl = "https://www.ardmediathek.de/serie/{id}",
            SearchUrl = "https://www.ardmediathek.de/suche/{title}",
            Mediathek = "ARD",
        });
        config.Providers.Add(new Provider
        {
            Key = "arte-pl",
            Name = "ARTE PL",
            SearchUrl = "https://www.arte.tv/pl/search/?q={title}",
            Mediathek = string.Empty,
        });
        config.Tvs.Add(new Tv { Name = "living-room", Label = "Living room", Kind = "apple" });
        config.Tvs.Add(new Tv { Name = "bedroom", Label = string.Empty, Kind = "android" });

        var settings = ScriptSettings.From(config);

        Assert.True(settings.FeedSaving);
        Assert.Equal(2, settings.Providers.Count);
        Assert.True(settings.Providers["ard"].Mediathek);
        Assert.False(settings.Providers["arte-pl"].Mediathek);
        Assert.Equal("ARD Mediathek", settings.Providers["ard"].Name);

        Assert.Equal(2, settings.Tvs.Count);
        Assert.Equal("Living room", settings.Tvs[0].Label);
        Assert.Equal("bedroom", settings.Tvs[1].Label);

        var json = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("secret-tmdb-key-123", json, System.StringComparison.Ordinal);
        Assert.DoesNotContain("secret-bridge-token-456", json, System.StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1:8787", json, System.StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutTvBridgeOrMediathekSavingThoseFeaturesAreOffInScriptSettings()
    {
        var config = new PluginConfiguration
        {
            TvBridgeUrl = string.Empty,
            MediathekSaving = false,
            FeedSaving = false,
        };
        config.Providers.Add(new Provider
        {
            Key = "ard",
            Name = "ARD Mediathek",
            SearchUrl = "https://www.ardmediathek.de/suche/{title}",
            Mediathek = "ARD",
        });
        config.Tvs.Add(new Tv { Name = "living-room", Label = "Living room", Kind = "apple" });

        var settings = ScriptSettings.From(config);

        Assert.Empty(settings.Tvs);
        Assert.False(settings.Providers["ard"].Mediathek);
        Assert.False(settings.FeedSaving);
    }
}
