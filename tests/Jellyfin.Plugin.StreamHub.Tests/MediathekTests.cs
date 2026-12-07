// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.StreamHub.Mediathek;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class MediathekTests
{
    private static JsonElement Entry(string title, string url, string topic = "Tatort", string extra = "")
        => JsonDocument.Parse($"{{\"channel\":\"ARD\",\"topic\":\"{topic}\",\"title\":\"{title}\",\"url_video_hd\":\"{url}\",\"timestamp\":1796152500,\"duration\":5318{extra}}}").RootElement;

    [Fact]
    public void TheResultsNeedTheTitleAsWordsAndSkipVariantsAndRepeats()
    {
        var found = MediathekClient.Filter("Tatort", new[]
        {
            Entry("Tatort: Friss oder stirb", "https://a/1.mp4", extra: ",\"url_subtitle\":\"https://a/1.xml\""),
            Entry("Tatort: Friss oder stirb (Audiodeskription)", "https://a/2.mp4"),
            Entry("Tatort: Friss oder stirb", "https://a/1.mp4"),
            Entry("Polizeiruf 110", "https://a/3.mp4", topic: "Polizeiruf"),
            Entry("Tatortreiniger", "https://a/4.mp4", topic: "Comedy"),
            Entry("Tatort: ohne Video", string.Empty),
        });
        var entry = Assert.Single(found);
        Assert.Equal("https://a/1.mp4", entry.Video);
        Assert.Equal("https://a/1.xml", entry.Subtitle);
        Assert.Equal(89, entry.Minutes);
        Assert.Equal(20, entry.Id.Length);
    }

    [Fact]
    public void TheQueryFiltersTheChannelAndClips()
    {
        using var query = JsonDocument.Parse(MediathekClient.Query("Babylon Berlin", "ARD"));
        Assert.Equal("ARD", query.RootElement.GetProperty("queries")[1].GetProperty("query").GetString());
        Assert.Equal(MediathekClient.MinSeconds, query.RootElement.GetProperty("duration_min").GetInt32());
    }

    private const string ArdTtml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><tt:tt xmlns:tt=\"http://www.w3.org/ns/ttml\" xml:lang=\"de\"><tt:body><tt:div>"
        + "<tt:p begin=\"10:00:01.000\" end=\"10:00:02.500\"><tt:span>Hallo</tt:span><tt:br/><tt:span>Welt</tt:span></tt:p>"
        + "<tt:p begin=\"10:01:00.000\" end=\"10:01:01.250\"><tt:span>Tschüss</tt:span></tt:p></tt:div></tt:body></tt:tt>";

    [Fact]
    public void ArdSubtitlesLoseTheBroadcastHours()
        => Assert.Equal("1\n00:00:01,000 --> 00:00:02,500\nHallo\nWelt\n\n2\n00:01:00,000 --> 00:01:01,250\nTschüss\n", Ttml.ToSrt(ArdTtml));

    [Fact]
    public void ZdfSubtitlesStartAtZero()
        => Assert.StartsWith("1\n00:00:01,000 --> 00:00:02,500\n", Ttml.ToSrt(ArdTtml.Replace("10:0", "00:0", StringComparison.Ordinal)), StringComparison.Ordinal);

    [Fact]
    public void AFilmIsNamedByTitleAndYearAnEpisodeByItsDate()
    {
        var film = new MediathekJob { Kind = "film", Name = "Tatort: Friss oder stirb", Year = 2018 };
        Assert.Equal(Path.Combine("/m", "films", "Tatort Friss oder stirb (2018)", "Tatort Friss oder stirb (2018).mp4"), MediathekDownloads.Target("/m", film));
        var episode = new MediathekJob { Kind = "series", Name = "Babylon Berlin", EpisodeTitle = "Folge 3/8", Aired = new DateOnly(2026, 11, 10) };
        Assert.Equal(Path.Combine("/m", "series", "Babylon Berlin", "Babylon Berlin 2026-11-10 Folge 3 8.mp4"), MediathekDownloads.Target("/m", episode));
        Assert.Equal("Untitled", MediathekDownloads.Safe(" .. "));
    }

    [Fact]
    public void PlaylistDetectionAndFfmpegArgumentsHandleHlsAndDashSafely()
    {
        var hls = new Uri("https://manifest.example.org/video/master.m3u8?token=abc");
        var dash = new Uri("https://manifest.example.org/video/stream.mpd");
        var mp4 = new Uri("https://cdn.example.org/video/file.mp4");

        Assert.True(MediathekDownloads.IsPlaylist(hls));
        Assert.True(MediathekDownloads.IsPlaylist(dash));
        Assert.False(MediathekDownloads.IsPlaylist(mp4));

        var args = MediathekDownloads.BuildFfmpegArguments(hls, "/tmp/out.mp4.part");
        Assert.Contains("-protocol_whitelist", args);
        Assert.Contains("http,https,tls,tcp,crypto", args);
        Assert.Contains(hls.ToString(), args);
        Assert.Contains("copy", args);
        Assert.Contains("mov_text", args);
        Assert.Contains("+faststart", args);
        Assert.Equal("mp4", args[^2]);
        Assert.Equal("/tmp/out.mp4.part", args[^1]);
    }
}
