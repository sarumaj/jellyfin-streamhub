// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Mediathek;

namespace Jellyfin.Plugin.StreamHub.Feeds;

/// <summary>
/// One feed's folder, as the feed lists it: per video a folder "Title [id]" (in its collection's
/// folders) with a .strm file holding the video's address, an NFO with its title, description and
/// date, its picture (folder.jpg) and subtitles. Jellyfin plays the address as it is. A video the
/// feed no longer lists goes. Pictures and subtitles are fetched once (their file kept after).
/// No Jellyfin types: tested with a stand-in.
/// </summary>
public partial class FeedSync
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly string _root;

    /// <summary>Initializes a new instance of the <see cref="FeedSync"/> class.</summary>
    /// <param name="http">For the feed (an address), pictures and subtitles.</param>
    /// <param name="root">The feed's folder (the library's).</param>
    public FeedSync(HttpClient http, string root)
    {
        _http = http;
        _root = root;
    }

    /// <summary>The feed: read from its file or address.</summary>
    /// <param name="http">For an address.</param>
    /// <param name="feed">The feed's settings.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>Its document.</returns>
    public static async Task<FeedDocument> ReadAsync(HttpClient http, Feed feed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(feed);
        var text = feed.Source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                   || feed.Source.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? await http.GetStringAsync(new Uri(feed.Source), cancellationToken).ConfigureAwait(false)
            : await File.ReadAllTextAsync(feed.Source, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<FeedDocument>(text, Json) ?? new FeedDocument();
    }

    /// <summary>A name safe as a folder or file name, on every system Jellyfin runs on.</summary>
    /// <param name="name">The name.</param>
    /// <returns>It without the characters a file name cannot have, at most 120 characters.</returns>
    public static string Clean(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var clean = Unsafe().Replace(name, " ");
        clean = Spaces().Replace(clean, " ").Trim().TrimEnd('.');
        return clean.Length > 120 ? clean[..120].TrimEnd() : clean;
    }

    /// <summary>Makes the folder hold exactly the feed's videos.</summary>
    /// <param name="document">The feed.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>What it did.</returns>
    public async Task<FeedReport> RunAsync(FeedDocument document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var report = new FeedReport();
        Directory.CreateDirectory(_root);
        var existing = Existing();
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in document.Items)
        {
            var id = Clean(item.Id);
            if (id.Length == 0 || item.Title.Trim().Length == 0 || !Uri.TryCreate(item.Video, UriKind.Absolute, out var video)
                || (video.Scheme != Uri.UriSchemeHttps && video.Scheme != Uri.UriSchemeHttp))
            {
                report.Notes.Add($"{item.Id}: no id, title or http(s) video address, left out");
                continue;
            }

            if (!wanted.Add(id))
            {
                report.Notes.Add($"{item.Id}: listed twice, the first kept");
                continue;
            }

            report.Items++;
            var folder = Path.Combine(new[] { _root }
                .Concat(item.Collection.Split('/').Select(Clean).Where(s => s.Length > 0))
                .Append($"{Clean(item.Title)} [{id}]")
                .ToArray());
            if (existing.TryGetValue(id, out var old) && old != folder)
            {
                // Renamed or moved to another collection: the folder moves, its files with it.
                Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
                Directory.Move(old, folder);
            }

            if (await WriteAsync(folder, item, cancellationToken).ConfigureAwait(false))
            {
                report.Written++;
            }
        }

        foreach (var (id, folder) in existing.Where(e => !wanted.Contains(e.Key)))
        {
            Directory.Delete(folder, recursive: true);
            report.Removed++;
        }

        RemoveEmptyFolders(_root);
        return report;
    }

    private static string Nfo(FeedItem item)
    {
        var movie = new XElement("movie", new XElement("title", item.Title.Trim()));
        if (item.Overview.Length > 0)
        {
            movie.Add(new XElement("plot", item.Overview.Trim()));
        }

        if (item.Published.Length >= 10 && DateOnly.TryParseExact(item.Published[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            movie.Add(new XElement("premiered", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            movie.Add(new XElement("year", date.Year));
        }

        if (item.Duration > 0)
        {
            // Jellyfin takes neither into a video's length (only ffprobe's, which a .strm does not
            // get): FeedRuntime reads them. The seconds (Kodi's field) for the exact length.
            movie.Add(new XElement("runtime", Math.Max(1, (int)Math.Round(item.Duration / 60.0))));
            movie.Add(new XElement("fileinfo", new XElement("streamdetails", new XElement("video", new XElement("durationinseconds", item.Duration)))));
        }

        return new XDocument(new XDeclaration("1.0", "utf-8", "yes"), movie).Declaration + "\n" + movie + "\n";
    }

    private static bool WriteText(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content)
        {
            return false;
        }

        File.WriteAllText(path, content, new UTF8Encoding(false));
        return true;
    }

    private static void RemoveEmptyFolders(string folder)
    {
        foreach (var child in Directory.EnumerateDirectories(folder).ToList())
        {
            RemoveEmptyFolders(child);
            if (!Directory.EnumerateFileSystemEntries(child).Any())
            {
                Directory.Delete(child);
            }
        }
    }

    [GeneratedRegex(@"[\\/:*?""<>|\x00-\x1f\[\]]")]
    private static partial Regex Unsafe();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@" \[([^\[\]]+)\]$")]
    private static partial Regex IdSuffix();

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,20}$")]
    private static partial Regex Language();

    /// <summary>The videos' folders on disk by id: those whose name ends in " [id]" and that hold a .strm file.</summary>
    private Dictionary<string, string> Existing()
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var folder in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
        {
            var match = IdSuffix().Match(Path.GetFileName(folder));
            if (match.Success && Directory.EnumerateFiles(folder, "*.strm").Any())
            {
                found.TryAdd(match.Groups[1].Value, folder);
            }
        }

        return found;
    }

    private async Task<bool> WriteAsync(string folder, FeedItem item, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var name = Clean(item.Title);
        var changed = false;

        // One .strm and NFO per folder, and its subtitles, under the title's current name (a renamed
        // video's old subtitles go, and are fetched again under the new one).
        foreach (var stale in Directory.EnumerateFiles(folder)
                     .Where(f => f.EndsWith(".strm", StringComparison.Ordinal) || f.EndsWith(".nfo", StringComparison.Ordinal)
                                 || f.EndsWith(".vtt", StringComparison.Ordinal) || f.EndsWith(".srt", StringComparison.Ordinal))
                     .Where(f => !Path.GetFileName(f).StartsWith(name + ".", StringComparison.Ordinal))
                     .ToList())
        {
            File.Delete(stale);
            changed = true;
        }

        changed |= WriteText(Path.Combine(folder, name + ".strm"), item.Video.Trim() + "\n");
        changed |= WriteText(Path.Combine(folder, name + ".nfo"), Nfo(item));
        if (item.Image.Length > 0)
        {
            changed |= await FetchOnceAsync(item.Image, Path.Combine(folder, "folder.jpg"), cancellationToken).ConfigureAwait(false);
        }

        foreach (var (language, url) in item.Subtitles)
        {
            if (!Language().IsMatch(language))
            {
                continue;
            }

            changed |= await FetchSubtitleAsync(url, folder, name, language, cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }

    private async Task<bool> FetchSubtitleAsync(string url, string folder, string name, string language, CancellationToken cancellationToken)
    {
        var vttPath = Path.Combine(folder, $"{name}.{language}.vtt");
        var srtPath = Path.Combine(folder, $"{name}.{language}.srt");
        if (File.Exists(vttPath) || File.Exists(srtPath) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        try
        {
            var bytes = await _http.GetByteArrayAsync(uri, cancellationToken).ConfigureAwait(false);
            var text = Encoding.UTF8.GetString(bytes);
            if (text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<'))
            {
                var srt = Ttml.ToSrt(text);
                if (srt.Length == 0)
                {
                    return false;
                }

                var temporary = srtPath + ".tmp";
                await File.WriteAllTextAsync(temporary, srt, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                File.Move(temporary, srtPath, overwrite: true);
                return true;
            }

            var path = url.Contains(".srt", StringComparison.OrdinalIgnoreCase) ? srtPath : vttPath;
            var tmp = path + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (HttpRequestException)
        {
            // A subtitle that fails now is tried again by the next run.
            return false;
        }
        catch (XmlException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task<bool> FetchOnceAsync(string url, string path, CancellationToken cancellationToken)
    {
        if (File.Exists(path) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        try
        {
            var bytes = await _http.GetByteArrayAsync(uri, cancellationToken).ConfigureAwait(false);
            var temporary = path + ".tmp";
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (HttpRequestException)
        {
            // A picture or subtitle that fails now is tried again by the next run.
            return false;
        }
    }
}
