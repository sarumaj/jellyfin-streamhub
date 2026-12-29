// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using Jellyfin.Plugin.StreamHub.Api;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Sharing;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

/// <summary>
/// A stand-in of the share site's API, with invented programs: logins by code (cookies and the
/// anti-forgery token checked on every request), what a link opens, its programs, signing. A
/// code can be withdrawn (its login answers 401) and the sessions dropped (the next request 401).
/// </summary>
internal sealed class ShareSiteStand : HttpMessageHandler
{
    public const string Code = "1111-2222-3333-4444";

    // Two programs to play (one the site lets download, one not) and a live one to leave out.
    public const string Programs = """
        [
          {
            "title": "",
            "key": "aaaaaaaa-1111-4111-8111-000000000001",
            "programType": "vod",
            "isPublished": true,
            "isActive": true,
            "isAudio": false,
            "status": "processed",
            "canDownload": true,
            "duration": 1800000,
            "publishedDate": "1793456565155",
            "timeZoneId": "Europe/Berlin",
            "thumbnail": "/assets/thumbnails/generic.jpg",
            "categoryProgramType": "publicTalk",
            "subcategory_name": "Talks",
            "chapters": [{"title": "Opening", "start": 0}, {"title": "Part two", "start": 600000}],
            "additionalFields": "{\"talkNumber\":42,\"themeAndFullName\":\"Why the Sky Is Blue - Alex Example\",\"date\":1793401200000}",
            "downloadUrls": [
              {"quality": "720", "programType": "vod", "isAudioOnly": false, "guid": "aaaaaaaa-1111-4111-8111-000000000001", "url": "https://stream.jw.org/media/download/one_2_fle.mp4"},
              {"quality": "540", "programType": "vod", "isAudioOnly": false, "guid": "aaaaaaaa-1111-4111-8111-000000000001", "url": "https://stream.jw.org/media/download/one_3_fle.mp4"},
              {"quality": "234_DOWNLOAD", "programType": "vod", "isAudioOnly": false, "guid": "aaaaaaaa-1111-4111-8111-000000000001", "url": "https://stream.jw.org/media/download/one_6_fle.mp4"},
              {"quality": "audioOnly", "programType": "vod", "isAudioOnly": false, "guid": "aaaaaaaa-1111-4111-8111-000000000001", "url": "https://stream.jw.org/media/download/one_7_fle.mp3"}
            ],
            "subtitles": [{"languageCode": "en", "url": "https://stream.jw.org/media/subtitles/one_en.vtt"}]
          },
          {
            "title": "A Short Film",
            "key": "aaaaaaaa-1111-4111-8111-000000000002",
            "programType": "vod",
            "isPublished": true,
            "status": "processed",
            "canDownload": false,
            "duration": 600000,
            "publishedDate": "1793456565155",
            "downloadUrls": [
              {"quality": "360", "programType": "vod", "isAudioOnly": false, "guid": "aaaaaaaa-1111-4111-8111-000000000002", "url": "https://stream.jw.org/media/download/two_4_fle.mp4"}
            ]
          },
          {
            "title": "Live now",
            "key": "aaaaaaaa-1111-4111-8111-000000000003",
            "programType": "live",
            "downloadUrls": []
          }
        ]
        """;

    private int _sessions;

    public HashSet<string> Valid { get; } = new() { Code };

    public List<string> Calls { get; } = new();

    public List<string> UserAgents { get; } = new();

    public List<string> Bodies { get; } = new();

    public string? Session { get; private set; }

    public string? Xsrf { get; private set; }

    /// <summary>Gets or sets the answers to give before the real one (e.g. 503s), for the programs' list.</summary>
    public Queue<HttpStatusCode> ProgramFailures { get; } = new();

    /// <summary>Gets or sets a status the link's endpoint answers with instead.</summary>
    public HttpStatusCode? LinkStatus { get; set; }

    /// <summary>Gets or sets a body the programs' list answers with instead (another shape).</summary>
    public string? ProgramsBody { get; set; }

    /// <summary>Gets or sets a value indicating whether the programs' list refuses every session (a login still works).</summary>
    public bool ProgramsRefused { get; set; }

    /// <summary>The server forgets its sessions (the next request with an old one gets 401).</summary>
    public void DropSessions() => Session = Xsrf = null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        Calls.Add(request.Method + " " + path);
        UserAgents.Add(request.Headers.UserAgent.ToString());
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        Bodies.Add(body);
        if (path == "/api/v1/auth/login/share")
        {
            var token = JsonNode.Parse(body)?["token"]?.GetValue<string>();
            if (token is null || !Valid.Contains(token))
            {
                return Json(HttpStatusCode.Unauthorized, "{\"message\":\"Unauthorized\",\"statusCode\":401}");
            }

            _sessions++;
            Session = "s" + _sessions;
            Xsrf = "x" + _sessions;
            var ok = new HttpResponseMessage(HttpStatusCode.Created);
            ok.Headers.Add("Set-Cookie", $"session_stream={Session}; Max-Age=86400; Path=/; HttpOnly; Secure");
            ok.Headers.Add("Set-Cookie", $"xsrf-token-stream={Xsrf}; Max-Age=86400; Path=/; Secure");
            return ok;
        }

        var cookie = request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join(";", cookies) : string.Empty;
        var xsrf = request.Headers.TryGetValues("xsrf-token-stream", out var headers) ? headers.First() : string.Empty;
        if (Session is null || !cookie.Contains("session_stream=" + Session, StringComparison.Ordinal) || xsrf != Xsrf)
        {
            return Json(HttpStatusCode.Unauthorized, "{\"message\":\"Unauthorized\",\"statusCode\":401}");
        }

        if (path.StartsWith("/api/v1/libraryBranch/library/link/", StringComparison.Ordinal))
        {
            return LinkStatus is { } status
                ? Json(status, "{}")
                : Json(HttpStatusCode.Created, "{\"resourceType\":\"librarySpecialty\",\"resourceGuid\":\"bbbbbbbb-2222-4222-8222-000000000001\"}");
        }

        if (path == "/api/v1/libraryBranch/home/vodProgram/specialty/bbbbbbbb-2222-4222-8222-000000000001")
        {
            return ProgramsRefused ? Json(HttpStatusCode.Unauthorized, "{}")
                : ProgramFailures.Count > 0 ? Json(ProgramFailures.Dequeue(), "{}")
                : Json(HttpStatusCode.OK, ProgramsBody ?? Programs);
        }

        if (path == "/api/v1/libraryBranch/program/presignURL" && request.Method == HttpMethod.Put)
        {
            var entry = JsonNode.Parse(body)!;
            var url = entry["url"]!.GetValue<string>();
            var expires = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds();
            return Json(HttpStatusCode.OK, new JsonObject { ["presignedUrl"] = $"{url}?Expires={expires}&Key-Pair-Id=KTEST&Signature=sig{Calls.Count}" }.ToJsonString());
        }

        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>The share links: their form and masking, the site's sessions, the library's folders, playing, saving and expiry.</summary>
public sealed class ShareLinkTests : IDisposable
{
    private const string Server = "http://127.0.0.1:8096";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "streamhub-share-" + Guid.NewGuid().ToString("N"));
    private readonly ShareSiteStand _site = new();
    private readonly FeedStand _assets = new();
    private readonly HttpClient _assetClient;
    private readonly PluginConfiguration _config;
    private readonly ShareLinkService _service;
    private string? _seedFile;

    public ShareLinkTests()
    {
        _assetClient = new HttpClient(_assets);
        _config = new PluginConfiguration
        {
            CatalogPath = Path.Combine(_root, "catalog"),
            ShareLinkSaveFolder = Path.Combine(_root, "saved"),
        };
        _config.ShareLinks.Add(new ShareLink { Url = "https://stream.jw.org/" + ShareSiteStand.Code, Label = "Talks", MaxHeight = 720 });
        var client = new JwStreamClient(_site, JwStreamClient.UserAgentFor("1.2.3"), (_, _) => Task.CompletedTask) { Gap = TimeSpan.Zero };
        _service = new ShareLinkService(Path.Combine(_root, "data"), client, () => _seedFile);
    }

    private string LinkFolder => Path.Combine(_root, "catalog", "shared", "Talks");

    private string TalkFolder => Path.Combine(LinkFolder, "2026-10-31 Why the Sky Is Blue – Alex Example (42) [aaaaaaaa-1111-4111-8111-000000000001]");

    public void Dispose()
    {
        _service.Dispose();
        _assetClient.Dispose();
        _assets.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Theory]
    [InlineData("https://stream.jw.org/1111-2222-3333-4444", "1111-2222-3333-4444")]
    [InlineData("  https://stream.jw.org/1111-2222-3333-4444/ ", "1111-2222-3333-4444")]
    [InlineData("1111-2222-3333-4444", "1111-2222-3333-4444")]
    [InlineData("http://stream.jw.org/1111-2222-3333-4444", null)]
    [InlineData("https://stream.example.org/1111-2222-3333-4444", null)]
    [InlineData("https://stream.jw.org/1111-2222-3333-4444?x=1", null)]
    [InlineData("https://stream.jw.org/home/1111-2222-3333-4444", null)]
    [InlineData("https://stream.jw.org/1111-2222-3333", null)]
    [InlineData("", null)]
    public void ALinkIsItsSiteAndACode(string link, string? code) => Assert.Equal(code, ShareLinks.CodeOf(link));

    [Fact]
    public void CodesAreMaskedAndIdsDoNotRevealThem()
    {
        var masked = ShareLinks.Mask("GET /link/1111-2222-3333-4444 and 9999-8888-7777-6666 and abcd-efgh-ijkl-mnop", "abcd-efgh-ijkl-mnop");
        Assert.DoesNotContain("1111", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("9999", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("abcd", masked, StringComparison.Ordinal);

        // A GUID is no code.
        Assert.Equal("aaaaaaaa-1111-4111-8111-000000000001", ShareLinks.Mask("aaaaaaaa-1111-4111-8111-000000000001"));

        var key = new byte[32];
        var id = ShareLinks.IdOf(key, ShareSiteStand.Code);
        Assert.Equal(id, ShareLinks.IdOf(key, ShareSiteStand.Code));
        Assert.Matches("^[0-9a-f]{16}$", id);
        Assert.NotEqual(id, ShareLinks.IdOf(new byte[32].Select(_ => (byte)1).ToArray(), ShareSiteStand.Code));
    }

    [Fact]
    public void ThePagesSaveKeepsCodesItNeverSaw()
    {
        var key = new byte[32];
        var current = new List<ShareLink> { new() { Url = "https://stream.jw.org/" + ShareSiteStand.Code, Label = "Old" } };
        var id = ShareLinks.IdOf(key, ShareSiteStand.Code);
        var incoming = new List<ShareLink>
        {
            new() { Id = id, Label = "Renamed", MaxHeight = 540 },
            new() { NewUrl = "5555-6666-7777-8888", Label = "New" },
            new() { Id = "0000000000000000", Label = "Unknown id, no link" },
            new() { Label = "Empty row" },
            new() { NewUrl = "https://stream.jw.org/" + ShareSiteStand.Code, Label = "The same link again" },
        };

        var merged = ShareLinks.Merge(incoming, current, key);

        Assert.Equal(2, merged.Count);
        Assert.Equal(("https://stream.jw.org/" + ShareSiteStand.Code, "Renamed", 540, id), (merged[0].Url, merged[0].Label, merged[0].MaxHeight, merged[0].Id));
        Assert.Equal(("5555-6666-7777-8888", ShareLinks.IdOf(key, "5555-6666-7777-8888")), (merged[1].Url, merged[1].Id));
        Assert.All(merged, l => Assert.Empty(l.NewUrl));
    }

    [Fact]
    public void TheCodeIsInTheSettingsFileButNotInTheirJson()
    {
        var config = new PluginConfiguration();
        config.ShareLinks.Add(new ShareLink { Id = "0123456789abcdef", Url = "https://stream.jw.org/" + ShareSiteStand.Code, NewUrl = "9999-9999-9999-9999", Label = "Talks" });

        var json = JsonSerializer.Serialize(config);
        Assert.DoesNotContain(ShareSiteStand.Code, json, StringComparison.Ordinal);
        Assert.Contains("0123456789abcdef", json, StringComparison.Ordinal);

        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        serializer.Serialize(writer, config);
        Assert.Contains(ShareSiteStand.Code, writer.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("9999-9999-9999-9999", writer.ToString(), StringComparison.Ordinal);
        using var reader = new StringReader(writer.ToString());
        var loaded = (PluginConfiguration)serializer.Deserialize(reader)!;
        Assert.Equal("https://stream.jw.org/" + ShareSiteStand.Code, loaded.ShareLinks.Single().Url);
    }

    [Fact]
    public void AProgramsTitleComesFromItsMetadata()
    {
        using var document = JsonDocument.Parse(ShareSiteStand.Programs);
        var programs = document.RootElement.EnumerateArray().Select(p => JwStreamClient.Parse(p, string.Empty)).ToList();

        var talk = programs[0]!;
        Assert.Equal("2026-10-31 Why the Sky Is Blue – Alex Example (42)", talk.Title);
        Assert.Equal(new DateOnly(2026, 10, 31), talk.Date);
        Assert.Equal(1800, talk.Seconds);
        Assert.Equal("00:00 Opening\n10:00 Part two", talk.Overview);
        Assert.Equal("https://stream.jw.org/assets/thumbnails/generic.jpg", talk.Image);
        Assert.True(talk.CanDownload);
        Assert.Equal(new[] { 720, 540, 234 }, talk.Videos.Select(v => v.Height));
        Assert.Equal(720, talk.Best(720)!.Height);
        Assert.Equal(540, talk.Best(600)!.Height);
        Assert.Equal(234, talk.Best(100)!.Height);
        Assert.Equal("en", talk.Subtitles.Single().Language);

        Assert.Equal("2026-10-31 A Short Film", programs[1]!.Title);
        Assert.False(programs[1]!.CanDownload);
        Assert.Null(programs[2]);
    }

    [Theory]
    [InlineData("Why the Sky Is Blue - Alex Example", "Why the Sky Is Blue – Alex Example (7)")]
    [InlineData("\"Quoted Theme\"- Alex Example", "\"Quoted Theme\" – Alex Example (7)")]
    [InlineData("A Theme – With a Dash - Alex Example", "A Theme – With a Dash – Alex Example (7)")]
    [InlineData("A Theme Without a Speaker?", "A Theme Without a Speaker? (7)")]
    public void ATalksThemeAndSpeakerArePartedWhereTheyCan(string both, string title)
    {
        var json = new JsonObject
        {
            ["key"] = "k1",
            ["title"] = string.Empty,
            ["additionalFields"] = new JsonObject { ["talkNumber"] = 7, ["themeAndFullName"] = both }.ToJsonString(),
            ["downloadUrls"] = new JsonArray(new JsonObject { ["quality"] = "720", ["url"] = "https://stream.jw.org/media/download/k1.mp4" }),
        }.ToJsonString();
        using var document = JsonDocument.Parse(json);
        Assert.Equal(title, JwStreamClient.Parse(document.RootElement, string.Empty)!.Title);
    }

    [Fact]
    public async Task ASessionIsKeptAndRenewedOn401()
    {
        var link = _service.Active(_config).Single();

        await _service.Client.ListAsync(link, CancellationToken.None);
        await _service.Client.ListAsync(link, CancellationToken.None);
        Assert.Equal(1, _service.Client.Logins);

        _site.DropSessions();
        var listing = await _service.Client.ListAsync(link, CancellationToken.None);
        Assert.Equal(2, _service.Client.Logins);
        Assert.Equal(2, listing.Programs.Count);

        // An honest user agent naming the plugin, never a browser's.
        Assert.All(_site.UserAgents, ua => Assert.StartsWith("Jellyfin-StreamHub/1.2.3 ", ua, StringComparison.Ordinal));
        Assert.DoesNotContain(_site.UserAgents, ua => ua.Contains("Mozilla", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ServerErrorsAreTriedAgainAndErrorsNeverHoldTheCode()
    {
        var link = _service.Active(_config).Single();
        _site.ProgramFailures.Enqueue(HttpStatusCode.ServiceUnavailable);
        _site.ProgramFailures.Enqueue(HttpStatusCode.TooManyRequests);
        Assert.Equal(2, (await _service.Client.ListAsync(link, CancellationToken.None)).Programs.Count);

        _site.LinkStatus = HttpStatusCode.Forbidden;
        var error = await Assert.ThrowsAsync<ShareLinkException>(() => _service.Client.ListAsync(link, CancellationToken.None));
        Assert.Contains("HTTP 403", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ShareSiteStand.Code, error.Message, StringComparison.Ordinal);
        Assert.Contains(ShareLinks.MaskedCode, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACheckTellsWhetherTheCodeLogsIn()
    {
        Assert.True(await _service.Client.CheckAsync(_service.Active(_config).Single(), CancellationToken.None));
        Assert.False(await _service.Client.CheckAsync(new ActiveLink("0000000000000000", "9999-9999-9999-9999", "x", "x", 720), CancellationToken.None));
    }

    [Fact]
    public async Task TheLibraryHoldsTheProgramsWithThePluginsPlayAddresses()
    {
        var report = await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);

        Assert.Equal((1, 2), (report.Links, report.Programs));
        Assert.Empty(report.Failed);
        var strm = File.ReadAllText(Path.Combine(TalkFolder, "2026-10-31 Why the Sky Is Blue – Alex Example (42).strm")).Trim();
        Assert.StartsWith(Server + ShareLinkService.PlayPrefix, strm, StringComparison.Ordinal);
        Assert.DoesNotContain(ShareSiteStand.Code, strm, StringComparison.Ordinal);
        var nfo = File.ReadAllText(Path.Combine(TalkFolder, "2026-10-31 Why the Sky Is Blue – Alex Example (42).nfo"));
        Assert.Contains("<runtime>30</runtime>", nfo, StringComparison.Ordinal);
        Assert.Contains("<durationinseconds>1800</durationinseconds>", nfo, StringComparison.Ordinal);
        Assert.Contains("<premiered>2026-10-31</premiered>", nfo, StringComparison.Ordinal);
        Assert.Contains("10:00 Part two", nfo, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(TalkFolder, "folder.jpg")));

        // The subtitle was signed before it was fetched.
        Assert.Contains(_assets.Calls, c => c == "/media/subtitles/one_en.vtt");
        Assert.Contains(_site.Bodies, b => b.Contains("\"programUrlType\":\"subtitle\"", StringComparison.Ordinal));

        var status = _service.Status(_config);
        var json = JsonSerializer.Serialize(status);
        Assert.DoesNotContain(ShareSiteStand.Code, json, StringComparison.Ordinal);
        Assert.Equal(("ok", 2), (status.Links.Single().State, status.Links.Single().Programs));
        Assert.DoesNotContain(ShareSiteStand.Code, string.Join('\n', Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".jpg", StringComparison.Ordinal)).Select(File.ReadAllText)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlayingSignsTheBestVideoOnceWhileItHolds()
    {
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        var strm = File.ReadAllText(Directory.EnumerateFiles(TalkFolder, "*.strm").Single()).Trim();
        var play = _service.PlayOf(strm)!.Value;
        Assert.Null(_service.PlayOf(strm[..^1] + (strm[^1] == '0' ? '1' : '0')));

        var first = await _service.SignedAsync(_config, play.Link, play.Program, CancellationToken.None);
        var second = await _service.SignedAsync(_config, play.Link, play.Program, CancellationToken.None);

        Assert.Equal(first, second);
        Assert.StartsWith("https://stream.jw.org/media/download/one_2_fle.mp4?Expires=", first!.ToString(), StringComparison.Ordinal);
        Assert.Single(_site.Bodies, b => b.Contains("\"programUrlType\":\"video\"", StringComparison.Ordinal));

        _config.ShareLinks[0].MaxHeight = 540;
        var lower = await _service.SignedAsync(_config, play.Link, play.Program, CancellationToken.None);
        Assert.Contains("one_3_fle.mp4", lower!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlaybackInfoGetsTheSignedAddress()
    {
        var info = new JsonObject
        {
            ["MediaSources"] = new JsonArray(
                new JsonObject { ["Id"] = "a", ["Path"] = Server + ShareLinkService.PlayPrefix + "0123456789abcdef/k?t=00" },
                new JsonObject { ["Id"] = "b", ["Path"] = "/media/film.mkv" }),
            ["PlaySessionId"] = "p",
        }.ToJsonString();

        var rewritten = await SharedPlayback.RewriteAsync(info, _ => Task.FromResult<Uri?>(new Uri("https://cdn.example.org/v.mp4?Signature=s")));
        var sources = JsonNode.Parse(rewritten!)!["MediaSources"]!.AsArray();
        Assert.Equal("https://cdn.example.org/v.mp4?Signature=s", sources[0]!["Path"]!.GetValue<string>());
        Assert.Equal("/media/film.mkv", sources[1]!["Path"]!.GetValue<string>());

        Assert.Null(await SharedPlayback.RewriteAsync("{\"MediaSources\":[{\"Path\":\"/media/film.mkv\"}]}", _ => throw new InvalidOperationException()));
        Assert.True(SharedPlayback.IsPlaybackInfo("POST", "/Items/0123/PlaybackInfo"));
        Assert.True(SharedPlayback.IsPlaybackInfo("GET", "/jellyfin/Items/0123/PlaybackInfo"));
        Assert.False(SharedPlayback.IsPlaybackInfo("GET", "/Items/0123"));
    }

    [Fact]
    public async Task OnlyAProgramTheSiteLetsDownloadIsSaved()
    {
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        var talk = Directory.EnumerateFiles(TalkFolder, "*.strm").Single();
        var film = Directory.EnumerateFiles(LinkFolder, "*.strm", SearchOption.AllDirectories).Single(f => f.Contains("Short Film", StringComparison.Ordinal));

        var save = _service.SaveOf(_config, talk)!;
        Assert.Equal(Path.Combine(_root, "saved", "Talks", Path.GetFileName(TalkFolder), Path.GetFileNameWithoutExtension(talk) + ".mp4"), save.Target);
        Assert.Equal(File.ReadAllText(talk).Trim() + "&save=1", save.Video.ToString());
        Assert.NotNull(_service.PlayOf(save.Video.ToString()));
        Assert.False(_service.MaySave(_config, save.Link.Id, "aaaaaaaa-1111-4111-8111-000000000002"));

        // A .strm whose address names another host: the save still goes to this server.
        var moved = Path.Combine(TalkFolder, Path.GetFileName(talk));
        File.WriteAllText(moved, File.ReadAllText(talk).Replace(Server, "https://elsewhere.example.org", StringComparison.Ordinal));
        Assert.StartsWith(Server + ShareLinkService.PlayPrefix, _service.SaveOf(_config, moved)!.Video.ToString(), StringComparison.Ordinal);
        Assert.Contains(save.Copies, c => c.EndsWith(".nfo", StringComparison.Ordinal));
        Assert.Contains(save.Copies, c => c.EndsWith("folder.jpg", StringComparison.Ordinal));
        Assert.Null(_service.SaveOf(_config, film));

        // A .strm elsewhere, or with a forged play address, is no program of a link.
        var forged = Path.Combine(LinkFolder, "Forged [x]", "Forged.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(forged)!);
        File.WriteAllText(forged, File.ReadAllText(talk).Trim()[..^4] + "0000");
        Assert.Null(_service.SaveOf(_config, forged));
    }

    [Fact]
    public async Task AnExpiredLinksProgramsGoAndItsSavedOnesStay()
    {
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        var talk = Directory.EnumerateFiles(TalkFolder, "*.strm").Single();
        var save = _service.SaveOf(_config, talk)!;
        Directory.CreateDirectory(Path.GetDirectoryName(save.Target)!);
        File.WriteAllText(save.Target, "saved video");

        _site.Valid.Clear();
        _site.DropSessions();
        var report = await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);

        Assert.Single(report.Expired);
        Assert.Empty(report.Failed);
        Assert.False(Directory.Exists(LinkFolder));
        Assert.True(File.Exists(save.Target));
        var status = _service.Status(_config).Links.Single();
        Assert.Equal("expired", status.State);
        Assert.NotNull(status.FailingSinceUtc);
        var since = status.FailingSinceUtc;

        // Still expired a run later: the date it started failing stays.
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        Assert.Equal(since, _service.Status(_config).Links.Single().FailingSinceUtc);
        Assert.Null(await _service.SignedAsync(_config, status.Id, "aaaaaaaa-1111-4111-8111-000000000001", CancellationToken.None));
    }

    [Fact]
    public async Task AFailureForNowKeepsTheFolder()
    {
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        _site.LinkStatus = HttpStatusCode.BadGateway;

        var report = await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);

        Assert.Single(report.Failed);
        Assert.True(Directory.Exists(TalkFolder));
        var status = _service.Status(_config).Links.Single();
        Assert.Equal("failing", status.State);
        Assert.Contains("HTTP 502", status.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(ShareSiteStand.Code, status.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARemovedLinksFolderGoes()
    {
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        _config.ShareLinks.Clear();

        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);

        Assert.False(Directory.Exists(LinkFolder));
        Assert.Empty(_service.Status(_config).Links);

        // Jellyfin skips the scan of an empty library folder, which would keep the programs: a
        // hidden file keeps it from being empty.
        var root = Path.Combine(_root, "catalog", "shared");
        Assert.Equal(new[] { ShareLinkService.RootMarker }, Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task TheLastExpiredLinkLeavesTheLibrarysFolderNotEmpty()
    {
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        _site.Valid.Clear();
        _site.DropSessions();

        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);

        Assert.False(Directory.Exists(LinkFolder));
        Assert.True(File.Exists(Path.Combine(_root, "catalog", "shared", ShareLinkService.RootMarker)));
    }

    [Theory]
    [InlineData(200, "https://cdn.example.org/v.mp4?Signature=s", 302)]
    [InlineData(206, "https://cdn.example.org/v.mp4?Signature=s", 302)]
    [InlineData(200, null, 404)]
    [InlineData(206, null, 404)]
    [InlineData(401, "https://cdn.example.org/v.mp4?Signature=s", 401)]
    [InlineData(403, "https://cdn.example.org/v.mp4?Signature=s", 403)]
    public async Task JellyfinsDownloadNeverHandsOutTheStrm(int jellyfin, string? signed, int expected)
    {
        const string Strm = Server + ShareLinkService.PlayPrefix + "0123456789abcdef/k?t=0123456789abcdef0123456789abcdef";
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Headers.Range = "bytes=0-";
        var body = new MemoryStream();
        context.Response.Body = body;
        string? rangeSeen = "unset";

        await SharedPlayback.GuardDownloadAsync(
            context,
            async () =>
            {
                rangeSeen = context.Request.Headers.Range.ToString();
                context.Response.StatusCode = jellyfin;
                await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(jellyfin < 300 ? Strm : "refused"));
            },
            file => Task.FromResult<(bool, Uri?)>((file.Contains(ShareLinkService.PlayPrefix, StringComparison.Ordinal), signed is null ? null : new Uri(signed))));

        Assert.Equal(string.Empty, rangeSeen);
        Assert.Equal(expected, context.Response.StatusCode);
        Assert.DoesNotContain("?t=", Encoding.UTF8.GetString(body.ToArray()), StringComparison.Ordinal);
        Assert.Equal(expected == 302 ? signed : null, context.Response.Headers.Location.ToString() is { Length: > 0 } l ? l : null);
    }

    [Fact]
    public async Task AnotherStrmsDownloadIsLeftAsItIs()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;

        await SharedPlayback.GuardDownloadAsync(
            context,
            () => context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("https://tv.example.org/live.m3u8")).AsTask(),
            _ => Task.FromResult<(bool, Uri?)>((false, null)));

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("https://tv.example.org/live.m3u8", Encoding.UTF8.GetString(body.ToArray()));
    }

    [Theory]
    [InlineData("GET", "/Items/0123456789abcdef0123456789abcdef/Download", true)]
    [InlineData("GET", "/jellyfin/Items/01234567-89ab-cdef-0123-456789abcdef/Download", true)]
    [InlineData("HEAD", "/Items/0123456789abcdef0123456789abcdef/Download", false)]
    [InlineData("GET", "/Items/0123456789abcdef0123456789abcdef/PlaybackInfo", false)]
    [InlineData("GET", "/Items/not-an-id/Download", false)]
    public void JellyfinsOwnDownloadOfAnItemIsRecognized(string method, string path, bool recognized)
        => Assert.Equal(recognized, SharedPlayback.DownloadOf(method, path) is not null);

    [Fact]
    public void TheWebScriptOffersSavingWithLinksButNeverTheirCodes()
    {
        var settings = ScriptSettings.From(_config, hasShareLinks: true);
        Assert.True(settings.FeedSaving);
        Assert.DoesNotContain(ShareSiteStand.Code, JsonSerializer.Serialize(settings), StringComparison.Ordinal);
        Assert.False(ScriptSettings.From(_config, hasShareLinks: false).FeedSaving);
    }

    [Fact]
    public async Task ARefusalWithAFreshSessionIsNoExpiry()
    {
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        _site.ProgramsRefused = true;

        var report = await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);

        Assert.Single(report.Failed);
        Assert.Empty(report.Expired);
        Assert.True(Directory.Exists(TalkFolder));
    }

    [Fact]
    public async Task AnAnswerOfAnotherShapeKeepsTheFolder()
    {
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        _site.ProgramsBody = "{\"message\": \"maintenance\"}";

        var report = await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);

        Assert.Single(report.Failed);
        Assert.True(Directory.Exists(TalkFolder));
        Assert.Contains("unexpected shape", _service.Status(_config).Links.Single().Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtherFilesKeepARemovedLinksFolder()
    {
        await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);
        File.WriteAllText(Path.Combine(LinkFolder, "notes.txt"), "someone's own file");
        _config.ShareLinks.Clear();

        var report = await _service.SyncAsync(_config, Server, _assetClient, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(LinkFolder, "notes.txt")));
        Assert.Contains(report.Notes, n => n.Contains("left in place", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAnswerWhoseSigningFailsLosesItsToken()
    {
        var path = Server + ShareLinkService.PlayPrefix + "0123456789abcdef/k?t=0123456789abcdef0123456789abcdef";
        var info = new JsonObject { ["MediaSources"] = new JsonArray(new JsonObject { ["Path"] = path }) }.ToJsonString();

        var nothing = await SharedPlayback.RewriteAsync(info, _ => Task.FromResult<Uri?>(null));
        var failing = await SharedPlayback.RewriteAsync(info, _ => throw new ShareLinkException("down"));

        Assert.All(new[] { nothing, failing }, answer => Assert.DoesNotContain("?t=", answer!, StringComparison.Ordinal));
    }

    [Fact]
    public void ACodeInALabelIsMaskedAndALostKeyKeepsTheLinks()
    {
        _config.ShareLinks[0].Label = "Talks " + ShareSiteStand.Code;
        Assert.DoesNotContain(ShareSiteStand.Code, _service.Active(_config).Single().Label, StringComparison.Ordinal);

        var oldKey = new byte[32];
        var current = new List<ShareLink> { new() { Id = ShareLinks.IdOf(oldKey, ShareSiteStand.Code), Url = ShareSiteStand.Code } };
        var newKey = Enumerable.Repeat((byte)7, 32).ToArray();
        var merged = ShareLinks.Merge(new[] { new ShareLink { Id = current[0].Id, Label = "Talks" } }, current, newKey);
        Assert.Equal((ShareSiteStand.Code, ShareLinks.IdOf(newKey, ShareSiteStand.Code)), (merged.Single().Url, merged.Single().Id));
    }

    [Fact]
    public void TheKeyIsMadeOnceAndKept()
    {
        var path = Path.Combine(_root, "key", "share-links.key");
        var first = ShareLinks.Key(path);
        Assert.Equal(first, ShareLinks.Key(path));
        Assert.Equal(32, first.Length);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    [Fact]
    public void ASeedFileAddsEachLinkOnceAndTheSettingsKeepTheirEdits()
    {
        _seedFile = Path.Combine(_root, "links.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(_seedFile, "{\"links\": [{\"url\": \"" + ShareSiteStand.Code + "\", \"label\": \"From the file\"},"
            + " {\"url\": \"5555-6666-7777-8888\", \"label\": \"Second\", \"maxHeight\": 360}, {\"url\": \"nonsense\"}, null]}");

        var notes = new List<string>();
        Assert.True(_service.SeedFromFile(_config, notes));

        // The link the settings had keeps its label; the new one is added; both are remembered.
        Assert.Equal(new[] { "Talks", "Second" }, _config.ShareLinks.Select(l => l.Label));
        Assert.Equal(360, _config.ShareLinks[1].MaxHeight);
        Assert.Equal(2, _config.ShareLinkSeeds.Count);
        Assert.Equal("Seed 3: not a share link, left out", notes.Single());
        Assert.False(_service.SeedFromFile(_config));

        // The admin edits one and removes the other; a restart (a new service, the same data) and
        // the next seeding change nothing.
        _config.ShareLinks[0].Label = "Renamed";
        _config.ShareLinks.RemoveAt(1);
        var client = new JwStreamClient(_site, "test", (_, _) => Task.CompletedTask);
        using var restarted = new ShareLinkService(Path.Combine(_root, "data"), client, () => _seedFile);
        Assert.False(restarted.SeedFromFile(_config));
        Assert.Equal("Renamed", _config.ShareLinks.Single().Label);

        // A link new to the file is added then.
        File.WriteAllText(_seedFile, "[{\"url\": \"9999-0000-9999-0000\", \"label\": \"Third\"}]");
        Assert.True(restarted.SeedFromFile(_config));
        Assert.Equal(new[] { "Renamed", "Third" }, _config.ShareLinks.Select(l => l.Label));
    }

    [Fact]
    public void AnUnreadableSeedFileChangesNothing()
    {
        _seedFile = Path.Combine(_root, "links.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(_seedFile, "[{\"url\": \"5555-6666-7777-8888\", broken");

        var notes = new List<string>();
        Assert.False(_service.SeedFromFile(_config, notes));
        Assert.Single(_config.ShareLinks);
        Assert.DoesNotContain("5555", notes.Single(), StringComparison.Ordinal);

        File.Delete(_seedFile);
        Assert.False(_service.SeedFromFile(_config));
    }

    [Fact]
    public void ThePagesSaveKeepsTheSeededIds()
    {
        var key = new byte[32];
        var current = new PluginConfiguration();
        current.ShareLinks.Add(new ShareLink { Url = ShareSiteStand.Code, Label = "Talks" });
        current.ShareLinkSeeds.Add("aaaaaaaaaaaaaaaa");
        current.ShareLinkSeeds.Add(ShareLinks.IdOf(key, ShareSiteStand.Code));

        // A page read before the second seed came: its save keeps both, and the code.
        var incoming = new PluginConfiguration();
        incoming.ShareLinks.Add(new ShareLink { Id = ShareLinks.IdOf(key, ShareSiteStand.Code), Label = "Talks" });
        incoming.ShareLinkSeeds.Add("aaaaaaaaaaaaaaaa");
        ShareLinks.MergeSettings(incoming, current, key);

        Assert.Equal(current.ShareLinkSeeds, incoming.ShareLinkSeeds);
        Assert.Equal(ShareSiteStand.Code, incoming.ShareLinks.Single().Url);

        // A link seeded after the page read the settings survives its save; one the page knew and
        // left out is removed.
        current.ShareLinks.Add(new ShareLink { Url = "5555-6666-7777-8888", Label = "Seeded later" });
        current.ShareLinkSeeds.Add(ShareLinks.IdOf(key, "5555-6666-7777-8888"));
        var stale = new PluginConfiguration();
        stale.ShareLinks.Add(new ShareLink { Id = ShareLinks.IdOf(key, ShareSiteStand.Code), Label = "Talks" });
        stale.ShareLinkSeeds.Add(ShareLinks.IdOf(key, ShareSiteStand.Code));
        ShareLinks.MergeSettings(stale, current, key);
        Assert.Equal(new[] { "Talks", "Seeded later" }, stale.ShareLinks.Select(l => l.Label));

        var knowing = new PluginConfiguration();
        knowing.ShareLinkSeeds.AddRange(current.ShareLinkSeeds);
        ShareLinks.MergeSettings(knowing, current, key);
        Assert.Empty(knowing.ShareLinks);
    }
}
