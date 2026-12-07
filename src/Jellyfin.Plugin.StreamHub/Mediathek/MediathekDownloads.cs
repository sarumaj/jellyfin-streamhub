// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

#pragma warning disable CA2227 // the queue's JSON

namespace Jellyfin.Plugin.StreamHub.Mediathek;

/// <summary>A Mediathek video to fetch into the library.</summary>
public class MediathekJob
{
    /// <summary>Gets or sets its id (the entry's).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets film or series.</summary>
    public string Kind { get; set; } = "film";

    /// <summary>Gets or sets the title (a series' name for an episode).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a film's year, 0 if unknown.</summary>
    public int Year { get; set; }

    /// <summary>Gets or sets an episode's own title.</summary>
    public string EpisodeTitle { get; set; } = string.Empty;

    /// <summary>Gets or sets when it was broadcast.</summary>
    public DateOnly Aired { get; set; }

    /// <summary>Gets or sets the video's address.</summary>
    public string Video { get; set; } = string.Empty;

    /// <summary>Gets or sets the subtitles' address, "" if none.</summary>
    public string Subtitle { get; set; } = string.Empty;

    /// <summary>Gets or sets how often it failed.</summary>
    public int Tries { get; set; }

    /// <summary>Gets or sets the video's path when not the Mediathek's (a saved feed video): kept as it is,
    /// a file there already counts as saved.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>Gets or sets files to copy beside the video, by their names (a feed video's NFO, picture, subtitles).</summary>
    public List<string> Copies { get; set; } = new();

    /// <summary>Gets or sets the library to make on <see cref="LibraryFolder"/> (home videos) when not the Mediathek's.</summary>
    public string Library { get; set; } = string.Empty;

    /// <summary>Gets or sets that library's folder.</summary>
    public string LibraryFolder { get; set; } = string.Empty;
}

/// <summary>
/// The downloads: a queue kept in the plugin's data folder (so a restart goes on), one download at
/// a time, then a scan. A Mediathek video goes into the Mediathek's libraries (made by the plugin),
/// its subtitles beside it; a feed's video to its own target, with the files its folder has beside
/// it (NFO, picture, subtitles), in its library (home videos, made by the plugin). A download that
/// fails three times is dropped (logged). Progressive MP4 streams are copied directly; HLS/DASH
/// playlists (.m3u8, .mpd) are remuxed losslessly into MP4 with Jellyfin's ffmpeg (-c:v copy -c:a copy).
/// </summary>
public partial class MediathekDownloads : BackgroundService
{
    /// <summary>A download that failed this often is dropped.</summary>
    public const int MaxTries = 3;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly SemaphoreSlim _signal = new(0);
    private readonly object _lock = new();
    private readonly IHttpClientFactory _http;
    private readonly ILibraryManager _library;
    private readonly IMediaEncoder _encoder;
    private readonly ILogger<MediathekDownloads> _logger;

    /// <summary>Initializes a new instance of the <see cref="MediathekDownloads"/> class.</summary>
    /// <param name="http">Jellyfin's HTTP clients.</param>
    /// <param name="library">Jellyfin's library.</param>
    /// <param name="encoder">Jellyfin's media encoder (provides the bundled ffmpeg path).</param>
    /// <param name="logger">The log.</param>
    public MediathekDownloads(IHttpClientFactory http, ILibraryManager library, IMediaEncoder encoder, ILogger<MediathekDownloads> logger)
    {
        _http = http;
        _library = library;
        _encoder = encoder;
        _logger = logger;
    }

    /// <summary>The folder of the saved videos: the settings', else the plugin's data folder.</summary>
    /// <param name="config">The settings.</param>
    /// <returns>The folder.</returns>
    public static string Root(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.MediathekFolder.Length > 0
            ? config.MediathekFolder
            : Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "mediathek");
    }

    /// <summary>Where a job's video goes: a film by its title and year, an episode by its date.</summary>
    /// <param name="root">The Mediathek's folder.</param>
    /// <param name="job">The job.</param>
    /// <returns>The video's path.</returns>
    public static string Target(string root, MediathekJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var name = Safe(job.Name);
        if (job.Kind == "film")
        {
            var title = job.Year > 0 ? string.Create(CultureInfo.InvariantCulture, $"{name} ({job.Year})") : name;
            return Path.Combine(root, "films", title, title + ".mp4");
        }

        // Jellyfin numbers episodes named "<series> <yyyy-mm-dd>" by their date.
        var aired = job.Aired.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return Path.Combine(root, "series", name, $"{name} {aired} {Safe(job.EpisodeTitle)}.mp4");
    }

    /// <summary>Whether the video address points to an HLS (.m3u8) or DASH (.mpd) manifest.</summary>
    /// <param name="video">The video's address.</param>
    /// <returns>True when ffmpeg must remux the manifest instead of a direct HTTP download.</returns>
    public static bool IsPlaylist(Uri video)
    {
        ArgumentNullException.ThrowIfNull(video);
        return video.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            || video.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Arguments for ffmpeg to remux an HLS/DASH stream losslessly into an MP4 file.</summary>
    /// <param name="video">The manifest URL.</param>
    /// <param name="outputPath">The destination file path (typically ending in .part).</param>
    /// <returns>The ffmpeg argument list.</returns>
    public static IReadOnlyList<string> BuildFfmpegArguments(Uri video, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        return new[]
        {
            "-nostdin",
            "-hide_banner",
            "-loglevel",
            "error",
            "-y",
            "-protocol_whitelist",
            "http,https,tls,tcp,crypto",
            "-i",
            video.ToString(),
            "-c:v",
            "copy",
            "-c:a",
            "copy",
            "-c:s",
            "mov_text",
            "-movflags",
            "+faststart",
            "-f",
            "mp4",
            outputPath,
        };
    }

    /// <summary>A file or folder name from a title: no separators or characters Windows refuses.</summary>
    /// <param name="name">The title.</param>
    /// <returns>The name.</returns>
    public static string Safe(string name)
    {
        var cleaned = Spaces().Replace(Unsafe().Replace(name ?? string.Empty, " "), " ").Trim(' ', '.');
        return cleaned.Length > 0 ? cleaned : "Untitled";
    }

    /// <summary>Whether a job of that id waits in the queue.</summary>
    /// <param name="id">The job's id.</param>
    /// <returns>Whether it waits.</returns>
    public bool Queued(string id)
    {
        lock (_lock)
        {
            return Load().Any(j => j.Id == id);
        }
    }

    /// <summary>Puts a job in the queue (once).</summary>
    /// <param name="job">The job.</param>
    public void Enqueue(MediathekJob job)
    {
        lock (_lock)
        {
            var jobs = Load();
            if (jobs.All(j => j.Id != job.Id))
            {
                jobs.Add(job);
                Save(jobs);
            }
        }

        _signal.Release();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            MediathekJob? job;
            lock (_lock)
            {
                job = Load().FirstOrDefault();
            }

            if (job is null)
            {
                await _signal.WaitAsync(stoppingToken).ConfigureAwait(false);
                continue;
            }

            var done = await FetchAsync(job, stoppingToken).ConfigureAwait(false);
            lock (_lock)
            {
                var jobs = Load();
                var stored = jobs.FirstOrDefault(j => j.Id == job.Id);
                if (stored is not null && (done || ++stored.Tries >= MaxTries))
                {
                    jobs.Remove(stored);
                }

                Save(jobs);
            }

            if (!done)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> FetchAsync(MediathekJob job, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var root = Root(config);
        if (job.Target.Length > 0 && File.Exists(job.Target))
        {
            return true;
        }

        var target = job.Target.Length > 0 ? job.Target : Free(Target(root, job));
        var part = target + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var client = _http.CreateClient(NamedClient.Default);
            var videoUri = new Uri(job.Video);
            if (IsPlaylist(videoUri))
            {
                await RemuxAsync(videoUri, part, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var response = await client.GetAsync(videoUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var output = File.Create(part);
                await using (output.ConfigureAwait(false))
                {
                    await response.Content.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
            }

            // The beside-files first: Jellyfin's scan finds the video with its metadata.
            foreach (var copy in job.Copies.Where(File.Exists))
            {
                File.Copy(copy, Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileName(copy)), overwrite: true);
            }

            File.Move(part, target);
            if (job.Subtitle.Length > 0)
            {
                var xml = await client.GetStringAsync(new Uri(job.Subtitle), cancellationToken).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.ChangeExtension(target, ".deu.srt"), Ttml.ToSrt(xml), cancellationToken).ConfigureAwait(false);
            }

            LogSaved(job.Name, job.EpisodeTitle, target);
            if (job.Library.Length > 0)
            {
                await EnsureLibraryAsync(job.Library, job.LibraryFolder).ConfigureAwait(false);
            }
            else
            {
                await EnsureLibrariesAsync(config, root).ConfigureAwait(false);
            }

            await _library.ValidateMediaLibrary(new Progress<double>(), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or System.Xml.XmlException or FormatException)
        {
            File.Delete(part);
            LogFailed(job.Name, job.Tries + 1, error.Message);
            return false;
        }
    }

    private async Task RemuxAsync(Uri video, string outputPath, CancellationToken cancellationToken)
    {
        var ffmpeg = _encoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpeg))
        {
            throw new IOException("ffmpeg path is not configured.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildFfmpegArguments(video, outputPath))
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new IOException("Could not start ffmpeg.");
        }
        catch (Win32Exception error)
        {
            throw new IOException($"Could not start ffmpeg: {error.Message}", error);
        }

        using (process)
        {
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                throw;
            }

            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0)
            {
                var detail = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
                throw new IOException(string.IsNullOrEmpty(detail) ? $"ffmpeg exited with code {process.ExitCode}." : $"ffmpeg failed: {detail}");
            }
        }
    }

    /// <summary>Makes the Mediathek's libraries where they are missing.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="root">The Mediathek's folder.</param>
    /// <returns>A task.</returns>
    public async Task EnsureLibrariesAsync(PluginConfiguration config, string root)
    {
        ArgumentNullException.ThrowIfNull(config);
        var existing = _library.GetVirtualFolders().Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, folder, type) in new[]
        {
            ("Mediathek films", "films", CollectionTypeOptions.movies),
            ("Mediathek series", "series", CollectionTypeOptions.tvshows),
        })
        {
            var path = Path.Combine(root, folder);
            Directory.CreateDirectory(path);
            if (!existing.Contains(name))
            {
                var options = new LibraryOptions
                {
                    PathInfos = new[] { new MediaPathInfo(path) },
                    PreferredMetadataLanguage = "de",
                    MetadataCountryCode = "DE",
                };
                await _library.AddVirtualFolder(name, type, options, refreshLibrary: false).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Makes a home videos library on the folder where none of that name is.</summary>
    /// <param name="name">The library's name.</param>
    /// <param name="folder">Its folder.</param>
    /// <returns>A task.</returns>
    public async Task EnsureLibraryAsync(string name, string folder)
    {
        Directory.CreateDirectory(folder);
        if (_library.GetVirtualFolders().Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var options = new LibraryOptions
        {
            PathInfos = new[] { new MediaPathInfo(folder) },
            EnableChapterImageExtraction = false,
            ExtractChapterImagesDuringLibraryScan = false,
            EnableTrickplayImageExtraction = false,
            ExtractTrickplayImagesDuringLibraryScan = false,
        };
        await _library.AddVirtualFolder(name, CollectionTypeOptions.homevideos, options, refreshLibrary: false).ConfigureAwait(false);
    }

    private static string Free(string path)
    {
        var candidate = path;
        for (var n = 2; File.Exists(candidate); n++)
        {
            candidate = Path.Combine(Path.GetDirectoryName(path)!, string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileNameWithoutExtension(path)} ({n}){Path.GetExtension(path)}"));
        }

        return candidate;
    }

    private static string QueuePath() => Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "mediathek-queue.json");

    private static List<MediathekJob> Load()
        => File.Exists(QueuePath())
            ? JsonSerializer.Deserialize<List<MediathekJob>>(File.ReadAllText(QueuePath())) ?? new List<MediathekJob>()
            : new List<MediathekJob>();

    private static void Save(List<MediathekJob> jobs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(QueuePath())!);
        File.WriteAllText(QueuePath() + ".tmp", JsonSerializer.Serialize(jobs, Json));
        File.Move(QueuePath() + ".tmp", QueuePath(), overwrite: true);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Saved: {Name} {Episode} into {Target}")]
    private partial void LogSaved(string name, string episode, string target);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saving {Name} failed (try {Try}): {Error}")]
    private partial void LogFailed(string name, int @try, string error);

    [GeneratedRegex("[\\\\/:*?\"<>|\\x00-\\x1f]+")]
    private static partial Regex Unsafe();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
