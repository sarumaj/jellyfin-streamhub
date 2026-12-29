// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Feeds;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

/// <summary>Pictures, subtitles and feeds at example addresses, recording the calls; /missing answers 404.</summary>
internal sealed class FeedStand : HttpMessageHandler
{
    public List<string> Calls { get; } = new();

    public string FeedJson { get; set; } = "{\"items\": []}";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        Calls.Add(path);
        if (path.StartsWith("/missing", StringComparison.Ordinal))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var body = path == "/feed.json"
            ? FeedJson
            : path == "/song.xml"
                ? "<?xml version=\"1.0\" encoding=\"utf-8\"?><tt xmlns=\"http://www.w3.org/ns/ttml\"><body><div><p begin=\"00:00:01.000\" end=\"00:00:03.000\">Hallo</p></div></body></tt>"
                : "content of " + path;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
    }
}

/// <summary>A feed's folder as its feed lists it.</summary>
public sealed class FeedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "streamhub-feed-" + Guid.NewGuid().ToString("N"));
    private readonly FeedStand _stand = new();
    private readonly HttpClient _client;

    public FeedTests()
    {
        _client = new HttpClient(_stand);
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

    private static FeedItem Song(string id = "song-1", string title = "Song: One?", string collection = "Children/Songs") => new()
    {
        Id = id,
        Title = title,
        Overview = "A song & more <b>",
        Collection = collection,
        Published = "2026-10-19T15:01:17.806Z",
        Image = "https://cdn.example.org/song.jpg",
        Video = "https://cdn.example.org/song_720p.mp4",
        Subtitles = { ["de"] = "https://cdn.example.org/song.vtt", ["../x"] = "https://cdn.example.org/bad.vtt" },
    };

    private string[] Files() => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private Task<FeedReport> Run(params FeedItem[] items)
    {
        var document = new FeedDocument();
        document.Items.AddRange(items);
        return new FeedSync(_client, _root).RunAsync(document, CancellationToken.None);
    }

    [Fact]
    public async Task AVideoGetsItsStrmNfoPictureAndSubtitlesInItsCollection()
    {
        var report = await Run(Song());

        Assert.Equal((1, 1, 0), (report.Items, report.Written, report.Removed));
        var folder = "Children/Songs/Song One [song-1]";
        Assert.Equal(
            new[] { $"{folder}/Song One.de.vtt", $"{folder}/Song One.nfo", $"{folder}/Song One.strm", $"{folder}/folder.jpg" },
            Files());
        Assert.Equal("https://cdn.example.org/song_720p.mp4\n", File.ReadAllText(Path.Combine(_root, folder, "Song One.strm")));
        var nfo = File.ReadAllText(Path.Combine(_root, folder, "Song One.nfo"));
        Assert.Contains("<title>Song: One?</title>", nfo, StringComparison.Ordinal);
        Assert.Contains("<plot>A song &amp; more &lt;b&gt;</plot>", nfo, StringComparison.Ordinal);
        Assert.Contains("<premiered>2026-10-19</premiered>", nfo, StringComparison.Ordinal);
        // A language that is no code is no file name.
        Assert.DoesNotContain("/bad.vtt", _stand.Calls);
    }

    [Fact]
    public async Task TtmlSubtitlesAreConvertedToSubRipOnce()
    {
        var item = Song();
        item.Subtitles.Clear();
        item.Subtitles["de"] = "https://cdn.example.org/song.xml";

        var report = await Run(item);

        Assert.Equal(1, report.Written);
        var folder = "Children/Songs/Song One [song-1]";
        var srtPath = Path.Combine(_root, folder, "Song One.de.srt");
        Assert.True(File.Exists(srtPath));
        Assert.Contains("00:00:01,000 --> 00:00:03,000\nHallo", File.ReadAllText(srtPath), StringComparison.Ordinal);

        _stand.Calls.Clear();
        var second = await Run(item);
        Assert.Equal(0, second.Written);
        Assert.Empty(_stand.Calls);
    }

    [Fact]
    public async Task ASecondRunChangesNothingAndFetchesNothing()
    {
        await Run(Song());
        _stand.Calls.Clear();

        var report = await Run(Song());

        Assert.Equal(0, report.Written);
        Assert.Empty(_stand.Calls);
    }

    [Fact]
    public async Task ARenamedOrMovedVideoKeepsItsFilesUnderItsNewName()
    {
        await Run(Song());
        _stand.Calls.Clear();

        await Run(Song(title: "Song Two", collection: "Family"));

        var folder = "Family/Song Two [song-1]";
        Assert.Equal(
            new[] { $"{folder}/Song Two.de.vtt", $"{folder}/Song Two.nfo", $"{folder}/Song Two.strm", $"{folder}/folder.jpg" },
            Files());
        // The picture moved with the folder; the subtitles came again under the new name.
        Assert.Equal(new[] { "/song.vtt" }, _stand.Calls);
        Assert.DoesNotContain("/song.jpg", _stand.Calls);
        Assert.False(Directory.Exists(Path.Combine(_root, "Children")));
    }

    [Fact]
    public async Task AVideoNoLongerListedGoesWithItsEmptyCollection()
    {
        await Run(Song(), Song(id: "talk-1", title: "Talk", collection: "Talks"));

        var report = await Run(Song());

        Assert.Equal(1, report.Removed);
        Assert.False(Directory.Exists(Path.Combine(_root, "Talks")));
        Assert.True(File.Exists(Path.Combine(_root, "Children/Songs/Song One [song-1]/Song One.strm")));
    }

    [Fact]
    public async Task UnusableItemsAreLeftOutWithANote()
    {
        var report = await Run(
            Song(),
            Song(),
            new FeedItem { Id = "x", Title = "No video" },
            new FeedItem { Id = "y", Title = "Local", Video = "file:///etc/passwd" },
            new FeedItem { Id = "", Title = "No id", Video = "https://cdn.example.org/a.mp4" });

        Assert.Equal(1, report.Items);
        Assert.Equal(4, report.Notes.Count);
    }

    [Fact]
    public async Task AFailedPictureIsTriedAgainByTheNextRun()
    {
        var song = Song();
        song.Image = "https://cdn.example.org/missing.jpg";
        await Run(song);
        Assert.DoesNotContain(Files(), f => f.EndsWith("folder.jpg", StringComparison.Ordinal));

        song.Image = "https://cdn.example.org/song.jpg";
        await Run(song);

        Assert.Contains(Files(), f => f.EndsWith("folder.jpg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFeedIsReadFromAFileOrAnAddress()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "feed.json");
        File.WriteAllText(file, "{\"items\": [{\"id\": \"a\", \"title\": \"A\", \"video\": \"https://cdn.example.org/a.mp4\", \"subtitles\": {\"pl\": \"https://cdn.example.org/a.vtt\"}}]}");
        _stand.FeedJson = File.ReadAllText(file);

        var fromFile = await FeedSync.ReadAsync(_client, new Feed { Source = file }, CancellationToken.None);
        var fromAddress = await FeedSync.ReadAsync(_client, new Feed { Source = "https://feeds.example.org/feed.json" }, CancellationToken.None);

        Assert.Equal("A", Assert.Single(fromFile.Items).Title);
        Assert.Equal("https://cdn.example.org/a.vtt", Assert.Single(fromAddress.Items).Subtitles["pl"]);
    }

    [Theory]
    [InlineData("Lerne von Jehovas Freunden – Elisa", "Lerne von Jehovas Freunden – Elisa")]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j", "a b c d e f g h i j")]
    [InlineData("  trailing dots...  ", "trailing dots")]
    [InlineData("[bracket] id", "bracket id")]
    public void NamesAreSafeOnEverySystem(string name, string clean)
    {
        Assert.Equal(clean, FeedSync.Clean(name));
    }
}

/// <summary>A .strm item's length from the NFO the plugin wrote beside it (Jellyfin takes a video's length from ffprobe only).</summary>
public sealed class FeedRuntimeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "streamhub-runtime-" + Guid.NewGuid().ToString("N"));

    public FeedRuntimeTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TheSecondsComeFirstThenTheMinutes()
    {
        var exact = Path.Combine(_root, "exact.nfo");
        File.WriteAllText(exact, "<movie><runtime>28</runtime><fileinfo><streamdetails><video><durationinseconds>1699</durationinseconds></video></streamdetails></fileinfo></movie>");
        var minutes = Path.Combine(_root, "minutes.nfo");
        File.WriteAllText(minutes, "<movie><runtime>30</runtime></movie>");
        var none = Path.Combine(_root, "none.nfo");
        File.WriteAllText(none, "<movie><title>x</title></movie>");
        var broken = Path.Combine(_root, "broken.nfo");
        File.WriteAllText(broken, "<movie><runtime>3");

        Assert.Equal(TimeSpan.FromSeconds(1699).Ticks, FeedRuntime.TicksOf(exact));
        Assert.Equal(TimeSpan.FromMinutes(30).Ticks, FeedRuntime.TicksOf(minutes));
        Assert.Null(FeedRuntime.TicksOf(none));
        Assert.Null(FeedRuntime.TicksOf(broken));
        Assert.Null(FeedRuntime.TicksOf(Path.Combine(_root, "missing.nfo")));
    }

    [Fact]
    public async Task AFeedsNfoGivesItsVideoItsLength()
    {
        var folder = Path.Combine(_root, "catalog", "feeds", "talks");
        using var http = new HttpClient(new FeedStand());
        var document = new FeedDocument();
        document.Items.Add(new FeedItem { Id = "one", Title = "One", Video = "https://cdn.example.org/one.mp4", Duration = 1699 });
        await new FeedSync(http, folder).RunAsync(document, CancellationToken.None);

        var strm = Directory.EnumerateFiles(folder, "*.strm", SearchOption.AllDirectories).Single();
        Assert.Equal(TimeSpan.FromSeconds(1699).Ticks, FeedRuntime.TicksOf(Path.ChangeExtension(strm, ".nfo")));
        Assert.True(FeedRuntime.IsOurs(strm, Path.Combine(_root, "catalog")));
        Assert.False(FeedRuntime.IsOurs(strm, Path.Combine(_root, "elsewhere")));
        Assert.False(FeedRuntime.IsOurs(Path.ChangeExtension(strm, ".mp4"), Path.Combine(_root, "catalog")));
        Assert.False(FeedRuntime.IsOurs(Path.Combine(_root, "catalog", "..", "outside.strm"), Path.Combine(_root, "catalog")));
    }
}
