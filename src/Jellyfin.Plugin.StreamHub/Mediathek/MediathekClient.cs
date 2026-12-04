// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Catalog;

namespace Jellyfin.Plugin.StreamHub.Mediathek;

/// <summary>A video of the public broadcasters' Mediathek, as MediathekViewWeb lists it.</summary>
public class MediathekEntry
{
    /// <summary>Gets or sets its id: from its video's address, short and stable.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the programme (a series' name, "Tatort").</summary>
    [JsonPropertyName("topic")]
    public string Topic { get; set; } = string.Empty;

    /// <summary>Gets or sets its title.</summary>
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets when it was broadcast (Unix seconds).</summary>
    [JsonPropertyName("aired")]
    public long Aired { get; set; }

    /// <summary>Gets or sets its length in minutes.</summary>
    [JsonPropertyName("minutes")]
    public int Minutes { get; set; }

    /// <summary>Gets or sets its video, HD where there is one.</summary>
    [JsonIgnore]
    public string Video { get; set; } = string.Empty;

    /// <summary>Gets or sets its subtitles (EBU-TT), "" if none.</summary>
    [JsonIgnore]
    public string Subtitle { get; set; } = string.Empty;
}

/// <summary>MediathekViewWeb's index of the German public broadcasters' videos (ARD, ZDF, …).</summary>
public partial class MediathekClient
{
    /// <summary>MediathekViewWeb's API.</summary>
    public static readonly Uri DefaultApi = new("https://mediathekviewweb.de/api/query");

    /// <summary>At most this many results; none shorter than this (trailers, clips).</summary>
    public const int MaxResults = 30;

    /// <summary>The shortest video the search lists, in seconds.</summary>
    public const int MinSeconds = 15 * 60;

    // The fields searched, and a video's addresses: HD first.
    private static readonly string[] TitleFields = { "topic", "title" };
    private static readonly string[] ChannelFields = { "channel" };
    private static readonly string[] VideoFields = { "url_video_hd", "url_video" };

    private readonly HttpClient _client;
    private readonly Uri _api;

    /// <summary>Initializes a new instance of the <see cref="MediathekClient"/> class.</summary>
    /// <param name="client">The HTTP client.</param>
    /// <param name="api">The API (tests: a stand-in).</param>
    public MediathekClient(HttpClient client, Uri? api = null)
    {
        _client = client;
        _api = api ?? DefaultApi;
    }

    /// <summary>The query of a title on a channel: the newest first, no clips.</summary>
    /// <param name="title">The title.</param>
    /// <param name="channel">The channel (ARD, ZDF).</param>
    /// <returns>The query's JSON.</returns>
    public static string Query(string title, string channel) => JsonSerializer.Serialize(new
    {
        queries = new object[]
        {
            new { fields = TitleFields, query = title },
            new { fields = ChannelFields, query = channel },
        },
        sortBy = "timestamp",
        sortOrder = "desc",
        future = false,
        offset = 0,
        size = MaxResults * 2,
        duration_min = MinSeconds,
    });

    /// <summary>The videos of a title on a channel.</summary>
    /// <param name="title">The title.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>The videos, the newest first.</returns>
    public async Task<List<MediathekEntry>> SearchAsync(string title, string channel, CancellationToken cancellationToken)
    {
        using var content = new StringContent(Query(title, channel), Encoding.UTF8, "text/plain");
        using var response = await _client.PostAsync(_api, content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new CatalogException($"MediathekViewWeb: HTTP {(int)response.StatusCode}");
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var data = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
            var results = data.RootElement.TryGetProperty("result", out var result) && result.TryGetProperty("results", out var list)
                ? list.EnumerateArray().ToList()
                : new List<JsonElement>();
            return Filter(title, results);
        }
    }

    /// <summary>The videos of the title, each once: the topic or title must hold it as words;
    /// audio description and sign language versions are left out (the plain one is enough).</summary>
    /// <param name="title">The title.</param>
    /// <param name="results">MediathekViewWeb's results.</param>
    /// <returns>The videos.</returns>
    public static List<MediathekEntry> Filter(string title, IEnumerable<JsonElement> results)
    {
        var words = new Regex(@"(?<!\w)" + Regex.Escape(title.ToLowerInvariant()) + @"(?!\w)", RegexOptions.CultureInvariant);
        var seen = new HashSet<string>();
        var out_ = new List<MediathekEntry>();
        foreach (var r in results)
        {
            var video = VideoFields.Select(k => TmdbClient.Str(r, k)).FirstOrDefault(v => v.Length > 0) ?? string.Empty;
            var name = (TmdbClient.Str(r, "topic") + " " + TmdbClient.Str(r, "title")).ToLowerInvariant();
            if (video.Length == 0 || !words.IsMatch(name) || Variant().IsMatch(name))
            {
                continue;
            }

            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(video)))[..20].ToLowerInvariant();
            if (!seen.Add(id))
            {
                continue;
            }

            out_.Add(new MediathekEntry
            {
                Id = id,
                Topic = TmdbClient.Str(r, "topic"),
                Title = TmdbClient.Str(r, "title"),
                Aired = r.TryGetProperty("timestamp", out var t) && t.TryGetInt64(out var at) ? at : 0,
                Minutes = (int)Math.Round((r.TryGetProperty("duration", out var d) && d.TryGetInt32(out var s) ? s : 0) / 60.0),
                Video = video,
                Subtitle = TmdbClient.Str(r, "url_subtitle"),
            });
            if (out_.Count == MaxResults)
            {
                break;
            }
        }

        return out_;
    }

    [GeneratedRegex(@"audiodeskription|gebärdensprache|\(ad\)|\(dgs\)", RegexOptions.CultureInvariant)]
    private static partial Regex Variant();
}
