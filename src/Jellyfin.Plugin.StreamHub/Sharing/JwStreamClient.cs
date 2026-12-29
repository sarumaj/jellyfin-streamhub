// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.StreamHub.Sharing;

/// <summary>A signed address of a program's video, and until when it holds.</summary>
/// <param name="Url">The address.</param>
/// <param name="ExpiresUtc">When its signature ends.</param>
public sealed record SignedVideo(Uri Url, DateTime ExpiresUtc);

/// <summary>
/// JW Stream's share links: a session per link (its code logs in, the site answers with session
/// cookies for 24 hours and an anti-forgery token the requests send back; logged in again when
/// the site answers 401), what a link opens, and the signed MP4 addresses the site hands out for
/// playing and downloading. Requests go only to the site, one at a time with a pause between them,
/// tried again with growing waits on 429 and server errors, under the plugin's own user agent.
/// The codes are never part of an error's message. No Jellyfin types: tested with a stand-in.
/// </summary>
public sealed partial class JwStreamClient : IDisposable
{
    /// <summary>The site.</summary>
    public static readonly Uri Site = new("https://" + ShareLinks.Host + "/");

    private const string SessionCookie = "session_stream";
    private const string XsrfCookie = "xsrf-token-stream";
    private const int Tries = 3;

    private readonly HttpClient _http;
    private readonly string _userAgent;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _last = DateTime.MinValue;

    /// <summary>Initializes a new instance of the <see cref="JwStreamClient"/> class.</summary>
    /// <param name="handler">The HTTP handler (without cookies of its own, without redirects).</param>
    /// <param name="userAgent">The plugin's user agent.</param>
    /// <param name="delay">The pauses (tests make them zero).</param>
    public JwStreamClient(HttpMessageHandler handler, string userAgent, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
        _userAgent = userAgent;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>Gets or sets the pause between two requests.</summary>
    public TimeSpan Gap { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Gets the number of logins made (for tests).</summary>
    public int Logins { get; private set; }

    /// <summary>The plugin's user agent: its name, version and home page.</summary>
    /// <param name="version">The plugin's version.</param>
    /// <returns>The user agent.</returns>
    public static string UserAgentFor(string version)
        => $"Jellyfin-StreamHub/{version} (+https://git.ciepiela.org/dawid/jellyfin-streamhub)";

    /// <summary>Whether a code logs in now (a fresh login, its session kept).</summary>
    /// <param name="link">The link.</param>
    /// <param name="cancellationToken">The cancellation.</param>
    /// <returns>True if it does; false if the site refuses it.</returns>
    public async Task<bool> CheckAsync(ActiveLink link, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(link);
        _sessions.TryRemove(link.Id, out _);
        try
        {
            await LoginAsync(link, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ShareLinkExpiredException)
        {
            return false;
        }
    }

    /// <summary>The programs the link opens.</summary>
    /// <param name="link">The link.</param>
    /// <param name="cancellationToken">The cancellation.</param>
    /// <returns>Its programs.</returns>
    public async Task<SharedListing> ListAsync(ActiveLink link, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(link);
        var listing = new SharedListing { ReadUtc = DateTime.UtcNow };
        using var opened = await GetJsonAsync(link, "api/v1/libraryBranch/library/link/" + Uri.EscapeDataString(link.Code), cancellationToken).ConfigureAwait(false);
        var resource = Expect(opened.RootElement, JsonValueKind.Object, "the link");
        if (Text(resource, "resourceType") == "librarySpecialty" && Text(resource, "resourceGuid") is { Length: > 0 } guid)
        {
            await AddProgramsAsync(link, guid, string.Empty, listing, cancellationToken).ConfigureAwait(false);
            return listing;
        }

        // Anything else: every specialty the session sees, each in a folder of its own.
        using var categories = await GetJsonAsync(link, "api/v1/libraryBranch/home/category", cancellationToken).ConfigureAwait(false);
        var specialties = new List<(string Key, string Name)>();
        foreach (var category in Items(Expect(categories.RootElement, JsonValueKind.Array, "the categories")))
        {
            if (Text(category, "categoryType") is not { Length: > 0 } type)
            {
                continue;
            }

            using var subs = await GetJsonAsync(link, "api/v1/libraryBranch/home/subCategory/" + Uri.EscapeDataString(type), cancellationToken).ConfigureAwait(false);
            foreach (var sub in Items(Expect(subs.RootElement, JsonValueKind.Array, "a category")))
            {
                if (sub.TryGetProperty("specialties", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    specialties.AddRange(list.EnumerateArray()
                        .Where(s => Text(s, "key") is { Length: > 0 })
                        .Select(s => (Text(s, "key")!, Text(s, "name") ?? string.Empty)));
                }
            }
        }

        foreach (var (key, name) in specialties.DistinctBy(s => s.Key))
        {
            await AddProgramsAsync(link, key, specialties.Count > 1 ? name : string.Empty, listing, cancellationToken).ConfigureAwait(false);
        }

        return listing;
    }

    /// <summary>A signed address of a video of the link's (valid a few hours).</summary>
    /// <param name="link">The link.</param>
    /// <param name="video">The video.</param>
    /// <param name="cancellationToken">The cancellation.</param>
    /// <returns>The signed address.</returns>
    public async Task<SignedVideo> SignAsync(ActiveLink link, SharedVideo video, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(video);
        return await SignEntryAsync(link, video.Entry, "video", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A program from the site's JSON, or null for one that is no video to play (live,
    /// unpublished, without an MP4).</summary>
    /// <param name="program">The site's program.</param>
    /// <param name="collection">Its folder below the link's.</param>
    /// <returns>The program.</returns>
    public static SharedProgram? Parse(JsonElement program, string collection)
    {
        var key = Text(program, "key") ?? string.Empty;
        if (!SafeKey().IsMatch(key)
            || (Text(program, "programType") is { } type && type != "vod")
            || Bool(program, "isPublished") == false || Bool(program, "isActive") == false || Bool(program, "isAudio") == true
            || (Text(program, "status") is { } status && status != "processed"))
        {
            return null;
        }

        var videos = new List<SharedVideo>();
        if (program.TryGetProperty("downloadUrls", out var downloads) && downloads.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in downloads.EnumerateArray())
            {
                var url = Text(entry, "url") ?? string.Empty;
                var height = Leading().Match(Text(entry, "quality") ?? string.Empty);
                if (Bool(entry, "isAudioOnly") != true && url.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && height.Success)
                {
                    videos.Add(new SharedVideo { Height = int.Parse(height.Value, CultureInfo.InvariantCulture), Entry = entry.GetRawText() });
                }
            }
        }

        if (videos.Count == 0)
        {
            return null;
        }

        var fields = Fields(program);
        var zone = Zone(Text(program, "timeZoneId"));
        var date = DateOf(Number(fields, "date"), zone) ?? DateOf(Number(program, "programDate"), zone) ?? DateOf(Number(program, "publishedDate"), zone);
        var thumbnail = Text(program, "thumbnail") ?? string.Empty;
        var result = new SharedProgram
        {
            Key = key,
            Title = TitleOf(program, fields, date),
            Overview = OverviewOf(program),
            Collection = collection,
            Date = date,
            Seconds = (int)Math.Min(int.MaxValue, (Number(program, "duration") ?? 0) / 1000),
            Image = thumbnail.StartsWith('/') && !thumbnail.StartsWith("//", StringComparison.Ordinal) ? new Uri(Site, thumbnail).ToString()
                : Uri.TryCreate(thumbnail, UriKind.Absolute, out var picture) && IsSites(picture) ? thumbnail : string.Empty,
            CanDownload = Bool(program, "canDownload") == true,
            Videos = videos.OrderByDescending(v => v.Height).ToList(),
        };
        foreach (var name in new[] { "subtitles", "subtitleUrls", "captions" })
        {
            if (program.TryGetProperty(name, out var subtitles) && subtitles.ValueKind == JsonValueKind.Array)
            {
                foreach (var subtitle in subtitles.EnumerateArray())
                {
                    var url = Text(subtitle, "url") ?? string.Empty;
                    var language = Text(subtitle, "languageCode") ?? Text(subtitle, "language") ?? Text(subtitle, "lang") ?? string.Empty;
                    if (Uri.TryCreate(url, UriKind.Absolute, out var address) && IsSites(address) && language.Length > 0)
                    {
                        result.Subtitles.Add(new SharedSubtitle { Language = language, Url = url });
                    }
                }
            }
        }

        return result;
    }

    /// <summary>A signed subtitle address (the site's media needs one), else the address as it is.</summary>
    /// <param name="link">The link.</param>
    /// <param name="subtitle">The subtitle.</param>
    /// <param name="cancellationToken">The cancellation.</param>
    /// <returns>The address to fetch.</returns>
    public async Task<string> SubtitleUrlAsync(ActiveLink link, SharedSubtitle subtitle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subtitle);
        if (!Uri.TryCreate(subtitle.Url, UriKind.Absolute, out var uri) || !string.Equals(uri.Host, ShareLinks.Host, StringComparison.OrdinalIgnoreCase)
            || !uri.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal))
        {
            return subtitle.Url;
        }

        var entry = new JsonObject { ["url"] = subtitle.Url, ["programType"] = "vod" }.ToJsonString();
        var signed = await SignEntryAsync(link, entry, "subtitle", cancellationToken).ConfigureAwait(false);
        return signed.Url.ToString();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }

    private static string TitleOf(JsonElement program, JsonElement? fields, DateOnly? date)
    {
        var title = (Text(program, "title") ?? string.Empty).Trim();
        var theme = string.Empty;
        var speaker = string.Empty;
        if (fields is { } f)
        {
            theme = (Text(f, "theme") ?? string.Empty).Trim();
            speaker = (Text(f, "fullName") ?? Text(f, "speaker") ?? string.Empty).Trim();
            var both = (Text(f, "themeAndFullName") ?? string.Empty).Trim();
            if (theme.Length == 0 && both.Length > 0)
            {
                // "Theme - Speaker" (also "Theme- Speaker", or an en dash): the last dash before a
                // space parts them, a theme may have one of its own. Without one, all of it.
                var parts = ThemeAndSpeaker().Match(both);
                theme = parts.Success ? parts.Groups[1].Value.Trim() : both;
                speaker = speaker.Length == 0 && parts.Success ? parts.Groups[2].Value.Trim() : speaker;
            }
        }

        var name = title.Length > 0 ? title : theme.Length > 0 ? theme : (Text(program, "subcategory_name") ?? string.Empty).Trim();
        name = name.Length > 0 ? name : "Program";
        if (speaker.Length > 0)
        {
            name += " – " + speaker;
        }

        if (fields is { } g && Number(g, "talkNumber") is { } number && number > 0)
        {
            name += string.Create(CultureInfo.InvariantCulture, $" ({number})");
        }

        // The date first: the folder lists the programs in their order.
        return date is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " " + name : name;
    }

    private static string OverviewOf(JsonElement program)
    {
        var lines = new List<string>();
        if (Text(program, "description") is { Length: > 0 } description)
        {
            lines.Add(description.Trim());
        }

        if (program.TryGetProperty("chapters", out var chapters) && chapters.ValueKind == JsonValueKind.Array)
        {
            foreach (var chapter in chapters.EnumerateArray())
            {
                var title = Text(chapter, "title") ?? Text(chapter, "name") ?? Text(chapter, "text") ?? string.Empty;
                var start = Number(chapter, "start") ?? Number(chapter, "startTime") ?? Number(chapter, "time") ?? Number(chapter, "offset");
                if (title.Trim().Length == 0)
                {
                    continue;
                }

                lines.Add(start is { } ms
                    ? TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture) + " " + title.Trim()
                    : title.Trim());
            }
        }

        return string.Join('\n', lines);
    }

    private static JsonElement? Fields(JsonElement program)
    {
        if (!program.TryGetProperty("additionalFields", out var fields))
        {
            return null;
        }

        if (fields.ValueKind == JsonValueKind.Object)
        {
            return fields.Clone();
        }

        if (fields.ValueKind == JsonValueKind.String && fields.GetString() is { Length: > 0 } text)
        {
            try
            {
                using var parsed = JsonDocument.Parse(text);
                return parsed.RootElement.ValueKind == JsonValueKind.Object ? parsed.RootElement.Clone() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;
    }

    private static TimeZoneInfo Zone(string? id)
        => id is { Length: > 0 } && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : TimeZoneInfo.Utc;

    private static DateOnly? DateOf(long? milliseconds, TimeZoneInfo zone)
    {
        if (milliseconds is not { } ms || ms <= 0 || ms > 253_402_300_799_000)
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, zone);
        return DateOnly.FromDateTime(local);
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? Bool(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static long? Number(JsonElement? element, string name)
    {
        if (element is not { ValueKind: JsonValueKind.Object } e || !e.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return (long)number;
        }

        return value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    // An answer of another shape (an error object, a changed API) fails the sync: it never reads
    // as a link without programs, which would empty its folder.
    private static JsonElement Expect(JsonElement element, JsonValueKind kind, string what)
        => element.ValueKind == kind ? element : throw new ShareLinkException($"The site's answer for {what} has an unexpected shape.");

    /// <summary>Whether an address is the site's own (its media, pictures and signed videos are).</summary>
    /// <param name="url">The address.</param>
    /// <returns>Whether it is https on the site or a jw.org host.</returns>
    internal static bool IsSites(Uri url)
        => url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort
           && (string.Equals(url.Host, ShareLinks.Host, StringComparison.OrdinalIgnoreCase) || url.Host.EndsWith(".jw.org", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<JsonElement> Items(JsonElement element)
        => element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static DateTime ExpiryOf(Uri url)
    {
        var match = Expires().Match(url.Query);
        return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : DateTime.UtcNow.AddHours(1);
    }

    private async Task AddProgramsAsync(ActiveLink link, string specialty, string collection, SharedListing listing, CancellationToken cancellationToken)
    {
        using var programs = await GetJsonAsync(link, "api/v1/libraryBranch/home/vodProgram/specialty/" + Uri.EscapeDataString(specialty), cancellationToken).ConfigureAwait(false);
        foreach (var program in Items(Expect(programs.RootElement, JsonValueKind.Array, "the programs")))
        {
            if (Parse(program, Feeds.FeedSync.Clean(collection)) is { } parsed && listing.Programs.All(p => p.Key != parsed.Key))
            {
                listing.Programs.Add(parsed);
            }
        }
    }

    private async Task<SignedVideo> SignEntryAsync(ActiveLink link, string entry, string kind, CancellationToken cancellationToken)
    {
        var body = JsonNode.Parse(entry) as JsonObject ?? throw new ShareLinkException("A video without its entry.");
        body["programUrlType"] = kind;
        using var answer = await SendJsonAsync(link, HttpMethod.Put, "api/v1/libraryBranch/program/presignURL", body.ToJsonString(), cancellationToken).ConfigureAwait(false);
        if (Text(answer.RootElement, "presignedUrl") is not { } signed || !Uri.TryCreate(signed, UriKind.Absolute, out var url) || !IsSites(url))
        {
            throw new ShareLinkException("The site signed no address.");
        }

        return new SignedVideo(url, ExpiryOf(url));
    }

    private Task<JsonDocument> GetJsonAsync(ActiveLink link, string path, CancellationToken cancellationToken)
        => SendJsonAsync(link, HttpMethod.Get, path, null, cancellationToken);

    private async Task<JsonDocument> SendJsonAsync(ActiveLink link, HttpMethod method, string path, string? body, CancellationToken cancellationToken)
    {
        for (var relogin = 0; ; relogin++)
        {
            var session = _sessions.TryGetValue(link.Id, out var known) && known.ExpiresUtc > DateTime.UtcNow
                ? known
                : await LoginAsync(link, cancellationToken).ConfigureAwait(false);
            using var response = await SendAsync(
                () =>
                {
                    var request = new HttpRequestMessage(method, new Uri(Site, path));
                    request.Headers.Accept.ParseAdd("application/json");
                    request.Headers.TryAddWithoutValidation("Cookie", $"{SessionCookie}={session.Cookie}; {XsrfCookie}={session.Xsrf}");
                    request.Headers.TryAddWithoutValidation(XsrfCookie, session.Xsrf);
                    if (body is not null)
                    {
                        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    }

                    return request;
                },
                link,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                // The session ended early: once more with a new one (a code that no longer logs in
                // ends there, in LoginAsync).
                _sessions.TryRemove(link.Id, out _);
                if (relogin == 0)
                {
                    continue;
                }

                // A fresh session refused too: not the code (its login worked), so not its expiry.
                throw new ShareLinkException(ShareLinks.Mask($"{method} /{path}: HTTP 401 with a fresh session", link.Code));
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ShareLinkException(ShareLinks.Mask($"{method} /{path}: HTTP {(int)response.StatusCode}", link.Code));
            }

            try
            {
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    return await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (JsonException)
            {
                throw new ShareLinkException(ShareLinks.Mask($"{method} /{path}: not JSON", link.Code));
            }
        }
    }

    private async Task<Session> LoginAsync(ActiveLink link, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["token"] = link.Code }.ToJsonString();
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, new Uri(Site, "api/v1/auth/login/share"))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            },
            link,
            cancellationToken).ConfigureAwait(false);
        Logins++;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new ShareLinkExpiredException();
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ShareLinkException($"Login: HTTP {(int)response.StatusCode}");
        }

        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        var maxAge = TimeSpan.FromHours(24);
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var line in setCookies)
            {
                var parts = line.Split(';', StringSplitOptions.TrimEntries);
                var pair = parts[0].Split('=', 2);
                if (pair.Length == 2)
                {
                    cookies[pair[0]] = pair[1];
                }

                foreach (var part in parts.Skip(1).Where(p => p.StartsWith("Max-Age=", StringComparison.OrdinalIgnoreCase)))
                {
                    if (int.TryParse(part[8..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 && TimeSpan.FromSeconds(seconds) < maxAge)
                    {
                        maxAge = TimeSpan.FromSeconds(seconds);
                    }
                }
            }
        }

        if (!cookies.TryGetValue(SessionCookie, out var sessionValue) || !cookies.TryGetValue(XsrfCookie, out var xsrf))
        {
            throw new ShareLinkException("Login: the site sent no session.");
        }

        // A few minutes early: a request never starts with a session about to end.
        var session = new Session(sessionValue, xsrf, DateTime.UtcNow + maxAge - TimeSpan.FromMinutes(5));
        _sessions[link.Id] = session;
        return session;
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, ActiveLink link, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var wait = _last + Gap - DateTime.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    await _delay(wait, cancellationToken).ConfigureAwait(false);
                }

                using var request = build();
                request.Headers.UserAgent.Clear();
                request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
                try
                {
                    response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException e)
                {
                    throw new ShareLinkException(ShareLinks.Mask($"{ShareLinks.Host} not reached ({e.HttpRequestError})", link.Code), e);
                }
                catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ShareLinkException($"{ShareLinks.Host} did not answer in time", e);
                }
                finally
                {
                    _last = DateTime.UtcNow;
                }
            }
            finally
            {
                _gate.Release();
            }

            var status = (int)response.StatusCode;
            if ((response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500) && attempt + 1 < Tries)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(4, attempt + 1));
                response.Dispose();
                await _delay(retryAfter < TimeSpan.FromMinutes(2) ? retryAfter : TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
                continue;
            }

            return response;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")]
    private static partial Regex SafeKey();

    [GeneratedRegex(@"^\d{3,4}")]
    private static partial Regex Leading();

    [GeneratedRegex(@"^(.*\S)\s*[-–—]\s+(\S.*)$")]
    private static partial Regex ThemeAndSpeaker();

    [GeneratedRegex(@"[?&]Expires=(\d+)")]
    private static partial Regex Expires();

    private sealed record Session(string Cookie, string Xsrf, DateTime ExpiresUtc);
}
