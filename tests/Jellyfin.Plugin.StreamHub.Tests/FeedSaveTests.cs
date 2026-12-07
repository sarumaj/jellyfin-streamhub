// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Feeds;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

/// <summary>Where a feed video's saved copy goes, and what it takes along, on folders FeedSync wrote.</summary>
public sealed class FeedSaveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "streamhub-save-" + Guid.NewGuid().ToString("N"));
    private readonly FeedStand _stand = new();
    private readonly HttpClient _client;
    private readonly PluginConfiguration _config;

    public FeedSaveTests()
    {
        _client = new HttpClient(_stand);
        _config = new PluginConfiguration
        {
            CatalogPath = Path.Combine(_root, "catalog"),
            FeedSaveFolder = Path.Combine(_root, "saved"),
            FeedSaving = true,
        };
        _config.Feeds.Add(new Feed { Key = "lessons", Library = "Lessons: online", Source = "unused" });
    }

    public void Dispose()
    {
        _client.Dispose();
        _stand.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private async Task<string> Folder()
    {
        var document = new FeedDocument();
        document.Items.Add(new FeedItem
        {
            Id = "song-1",
            Title = "Song One",
            Collection = "Children/Songs",
            Image = "https://cdn.example.org/song.jpg",
            Video = "https://cdn.example.org/song_720p.mp4",
            Subtitles = { ["de"] = "https://cdn.example.org/song.vtt" },
        });
        var feedRoot = FeedSyncTask.Root(_config, _config.Feeds[0]);
        await new FeedSync(_client, feedRoot).RunAsync(document, CancellationToken.None);
        return Path.Combine(feedRoot, "Children", "Songs", "Song One [song-1]");
    }

    [Fact]
    public async Task AFeedVideoIsSavedUnderItsLibraryAndFoldersWithItsFilesBeside()
    {
        var folder = await Folder();

        var save = FeedSaves.Of(_config, Path.Combine(folder, "Song One.strm"));

        Assert.NotNull(save);
        Assert.Equal("lessons", save.Feed.Key);
        Assert.Equal(new Uri("https://cdn.example.org/song_720p.mp4"), save.Video);
        Assert.Equal(
            Path.Combine(_root, "saved", "Lessons online", "Children", "Songs", "Song One [song-1]", "Song One.mp4"),
            save.Target);
        Assert.Equal(new[] { "Song One.de.vtt", "Song One.nfo", "folder.jpg" }, save.Copies.Select(Path.GetFileName));
    }

    [Fact]
    public async Task AnythingElseIsNoFeedVideo()
    {
        var folder = await Folder();
        var outside = Path.Combine(_root, "elsewhere.strm");
        File.WriteAllText(outside, "https://cdn.example.org/x.mp4\n");
        var local = Path.Combine(folder, "Local.strm");
        File.WriteAllText(local, "file:///etc/passwd\n");

        Assert.Null(FeedSaves.Of(_config, outside));
        Assert.Null(FeedSaves.Of(_config, local));
        Assert.Null(FeedSaves.Of(_config, Path.Combine(folder, "Song One.nfo")));
        Assert.Null(FeedSaves.Of(_config, Path.Combine(folder, "Missing.strm")));
        Assert.Null(FeedSaves.Of(_config, null));
        // A path climbing out of the feed's folder by .. is no feed video either.
        Assert.Null(FeedSaves.Of(_config, Path.Combine(FeedSyncTask.Root(_config, _config.Feeds[0]), "..", "..", "elsewhere.strm")));
    }

    [Fact]
    public async Task HlsAndDashStreamsCanBeSavedToMp4()
    {
        var folder = await Folder();
        var hls = Path.Combine(folder, "Stream.strm");
        File.WriteAllText(hls, "https://cdn.example.org/stream/master.m3u8?token=1\n");
        var dash = Path.Combine(folder, "Dash.strm");
        File.WriteAllText(dash, "https://cdn.example.org/stream/manifest.mpd\n");

        var hlsSave = FeedSaves.Of(_config, hls);
        var dashSave = FeedSaves.Of(_config, dash);

        Assert.NotNull(hlsSave);
        Assert.Equal(new Uri("https://cdn.example.org/stream/master.m3u8?token=1"), hlsSave.Video);
        Assert.EndsWith("Stream.mp4", hlsSave.Target, StringComparison.Ordinal);
        Assert.NotNull(dashSave);
        Assert.Equal(new Uri("https://cdn.example.org/stream/manifest.mpd"), dashSave.Video);
        Assert.EndsWith("Dash.mp4", dashSave.Target, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutAFolderTheSavesGoToThePluginsDataFolder()
    {
        Assert.EndsWith("saved", FeedSaves.Root(new PluginConfiguration()), StringComparison.Ordinal);
    }
}
