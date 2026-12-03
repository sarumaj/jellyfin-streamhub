// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO;
using System.Linq;
using System.Xml.Serialization;
using Jellyfin.Plugin.StreamHub.Configuration;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class ConfigurationTests
{
    [Fact]
    public void ThePresetsHaveKeysNamesTmdbIdsAndASearch()
    {
        var presets = ProviderPresets.Defaults().ToList();
        Assert.NotEmpty(presets);
        Assert.Equal(presets.Count, presets.Select(p => p.Key).Distinct().Count());
        Assert.All(presets, p =>
        {
            Assert.NotEmpty(p.Name);
            Assert.NotEmpty(p.TmdbIds);
            Assert.Contains("{title}", p.SearchUrl, System.StringComparison.Ordinal);
            Assert.True(p.MovieUrl.Length == 0 || p.MovieUrl.Contains("{id}", System.StringComparison.Ordinal));
        });
    }

    [Fact]
    public void SavedAndReadAgainTheProvidersAreNotDoubled()
    {
        // Jellyfin keeps the settings with XmlSerializer: a list with defaults would get the saved
        // ones added to them.
        var config = new PluginConfiguration();
        config.Providers.AddRange(ProviderPresets.Defaults());
        config.Tvs.Add(new Tv { Name = "living-room", Label = "Living room", Kind = "apple" });
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        serializer.Serialize(writer, config);
        using var reader = new StringReader(writer.ToString());
        var read = (PluginConfiguration)serializer.Deserialize(reader)!;
        Assert.Equal(config.Providers.Count, read.Providers.Count);
        Assert.Equal(config.Providers[0].TmdbIds, read.Providers[0].TmdbIds);
        Assert.Equal("living-room", Assert.Single(read.Tvs).Name);
    }
}
