// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Catalog;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Feeds;

#pragma warning disable CA2227 // JSON answers

namespace Jellyfin.Plugin.StreamHub.Sharing;

/// <summary>A share link's program to save: its play address, where it goes, what goes beside it.</summary>
/// <param name="Link">The link.</param>
/// <param name="Program">The program.</param>
/// <param name="Video">Its play address (the .strm file's).</param>
/// <param name="Target">The saved video's path.</param>
/// <param name="Copies">The files beside the .strm that go beside it (NFO, picture, subtitles).</param>
public sealed record SharedSave(ActiveLink Link, SharedProgram Program, Uri Video, string Target, IReadOnlyList<string> Copies);

/// <summary>What a sync of the share links did.</summary>
public class SharedReport
{
    /// <summary>Gets or sets the links in use.</summary>
    public int Links { get; set; }

    /// <summary>Gets or sets the programs they open.</summary>
    public int Programs { get; set; }

    /// <summary>Gets the links that failed for now (their labels): their folders stay.</summary>
    public List<string> Failed { get; } = new();

    /// <summary>Gets the links whose code no longer logs in (their labels): their folders went.</summary>
    public List<string> Expired { get; } = new();

    /// <summary>Gets the notes.</summary>
    public List<string> Notes { get; } = new();
}

/// <summary>A share link as the settings page sees it: no code.</summary>
public class SharedLinkStatus
{
    /// <summary>Gets or sets its id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets its label as entered (empty: none).</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Gets or sets its masked address.</summary>
    public string Masked { get; set; } = string.Empty;

    /// <summary>Gets or sets the best quality played.</summary>
    public int MaxHeight { get; set; }

    /// <summary>Gets or sets its state: unchecked, ok, failing or expired.</summary>
    public string State { get; set; } = "unchecked";

    /// <summary>Gets or sets since when it fails.</summary>
    public DateTime? FailingSinceUtc { get; set; }

    /// <summary>Gets or sets when it was last checked.</summary>
    public DateTime? CheckedUtc { get; set; }

    /// <summary>Gets or sets how many programs it opened last.</summary>
    public int Programs { get; set; }

    /// <summary>Gets or sets the last error (masked).</summary>
    public string Error { get; set; } = string.Empty;
}

/// <summary>The share links for the settings page.</summary>
public class SharedStatus
{
    /// <summary>Gets or sets a value indicating whether the links come from a provisioned file (the page cannot change them).</summary>
    public bool Provisioned { get; set; }

    /// <summary>Gets or sets the links.</summary>
    public List<SharedLinkStatus> Links { get; set; } = new();

    /// <summary>Gets or sets the notes about links left out.</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>
/// The share links' work: the library's folders (a folder per link, a .strm per program that holds
/// the plugin's own play address on this server), the listings and states kept in the plugin's data
/// folder, the play addresses (each signed with the plugin's key, so only the plugin's own .strm
/// files open one), the site's signed video addresses (asked for on playing, kept while they hold
/// another 45 minutes), and what a save of a program means. An expired link's folder goes (its
/// saved programs stay where they were saved). No Jellyfin types: tested with folders and a
/// stand-in of the site.
/// </summary>
public sealed partial class ShareLinkService : IDisposable
{
    /// <summary>The path below the server's address that plays a program.</summary>
    public const string PlayPrefix = "/StreamHub/Shared/Play/";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly TimeSpan SignedReuse = TimeSpan.FromMinutes(45);

    private readonly Func<string> _data;
    private readonly Func<string?> _provisioned;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, SharedListing> _listings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SignedVideo> _signed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _expiring = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reconcile = new(1, 1);
    private byte[]? _key;
    private (string Path, DateTime Written, long Length, List<ShareLink> Links)? _file;
    private string? _serverUrl;

    /// <summary>Initializes a new instance of the <see cref="ShareLinkService"/> class.</summary>
    /// <param name="data">The plugin's data folder (its key, the listings and states).</param>
    /// <param name="client">The site's client.</param>
    /// <param name="provisioned">The provisioned file's path, or null (read each time: a deployment may write it).</param>
    public ShareLinkService(string data, JwStreamClient client, Func<string?> provisioned)
        : this(() => data, client, provisioned)
    {
    }

    private ShareLinkService(Func<string> data, JwStreamClient client, Func<string?> provisioned)
    {
        _data = data;
        Client = client;
        _provisioned = provisioned;
    }

    /// <summary>Gets the site's client.</summary>
    public JwStreamClient Client { get; }

    /// <summary>Gets the plugin's key (made on first use).</summary>
    public byte[] Key
    {
        get
        {
            lock (_lock)
            {
                return _key ??= ShareLinks.Key(Path.Combine(_data(), "share-links.key"));
            }
        }
    }

    /// <summary>The service as Jellyfin runs it: the plugin's data folder, the provisioned file
    /// named by <see cref="ShareLinks.FileVariable"/>, an HTTP handler without cookies or redirects.</summary>
    /// <returns>The service.</returns>
    public static ShareLinkService Create()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var version = typeof(ShareLinkService).Assembly.GetName().Version?.ToString(3) ?? "0";
        var client = new JwStreamClient(handler, JwStreamClient.UserAgentFor(version));
        // The data folder asked for when needed: the plugin's, the same the settings' save uses.
        return new ShareLinkService(
            () => Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(),
            client,
            () => Environment.GetEnvironmentVariable(ShareLinks.FileVariable) is { Length: > 0 } file ? file : null);
    }

    /// <summary>The folder of the links' library: below the catalog's, "shared".</summary>
    /// <param name="config">The settings.</param>
    /// <returns>The folder.</returns>
    public static string Root(PluginConfiguration config) => Path.Combine(CatalogSyncTask.Root(config), "shared");

    /// <summary>The folder of the saved programs: the settings', else the plugin's data folder.</summary>
    /// <param name="config">The settings.</param>
    /// <returns>The folder.</returns>
    public static string SaveRoot(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.ShareLinkSaveFolder.Length > 0
            ? config.ShareLinkSaveFolder
            : Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "saved-shared");
    }

    /// <summary>Gets a value indicating whether the links come from a provisioned file.</summary>
    /// <returns>Whether they do.</returns>
    public bool Provisioned() => _provisioned() is not null;

    /// <summary>The links in use (a provisioned file that cannot be read: none, noted).</summary>
    /// <param name="config">The settings.</param>
    /// <param name="notes">Notes about the links left out.</param>
    /// <returns>The links.</returns>
    public List<ActiveLink> Active(PluginConfiguration config, List<string>? notes = null)
        => ActiveOrNull(config, notes) ?? new List<ActiveLink>();

    /// <summary>The links in use; null if the provisioned file cannot be read (noted).</summary>
    /// <param name="config">The settings.</param>
    /// <param name="notes">Notes about the links left out.</param>
    /// <returns>The links, or null.</returns>
    public List<ActiveLink>? ActiveOrNull(PluginConfiguration config, List<string>? notes = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var path = _provisioned();
        if (path is null)
        {
            return ShareLinks.Active(config, Key, null, notes);
        }

        try
        {
            // Read again only when the file changed (PlaybackInfo asks on every play).
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new FileNotFoundException();
            }

            var file = _file;
            if (file is not { } known || known.Path != path || known.Written != info.LastWriteTimeUtc || known.Length != info.Length)
            {
                file = (path, info.LastWriteTimeUtc, info.Length, ShareLinks.ReadFile(path));
                _file = file;
            }

            var copy = new PluginConfiguration();
            copy.ShareLinks.AddRange(file.Value.Links);
            var active = ShareLinks.Active(copy, Key, null, notes);

            // A file that lists links of which none is valid is a mistake, not "no links" (which
            // would empty the library): only an empty list means none.
            return active.Count == 0 && file.Value.Links.Count > 0 ? null : active;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // The file's content may hold codes: only the kind of failure is told.
            notes?.Add($"The provisioned share links could not be read ({e.GetType().Name})");
            return null;
        }
    }

    /// <summary>The play address of a program on this server.</summary>
    /// <param name="serverUrl">The server's own address (as it reaches itself).</param>
    /// <param name="link">The link's id.</param>
    /// <param name="program">The program's key.</param>
    /// <returns>The address.</returns>
    public string PlayUrl(string serverUrl, string link, string program)
        => serverUrl.TrimEnd('/') + PlayPrefix + link + "/" + program + "?t=" + Token(link, program);

    /// <summary>Whether a play address' token is the plugin's for that program.</summary>
    /// <param name="link">The link's id.</param>
    /// <param name="program">The program's key.</param>
    /// <param name="token">The token.</param>
    /// <returns>Whether it is.</returns>
    public bool Verify(string link, string program, string? token)
        => token is { Length: 32 } && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Token(link, program)), Encoding.ASCII.GetBytes(token));

    /// <summary>The link and program of a play address (its token checked), or null.</summary>
    /// <param name="url">An address (a .strm file's, a media source's path).</param>
    /// <returns>(link, program) or null.</returns>
    public (string Link, string Program)? PlayOf(string? url)
    {
        var match = PlayAddress().Match(url ?? string.Empty);
        return match.Success && Verify(match.Groups[2].Value, match.Groups[3].Value, match.Groups[4].Value)
            ? (match.Groups[2].Value, match.Groups[3].Value)
            : null;
    }

    /// <summary>The play address without its token (for an answer whose signing failed).</summary>
    /// <param name="url">A play address.</param>
    /// <returns>It without "?t=…".</returns>
    public static string WithoutToken(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var query = url.IndexOf('?', StringComparison.Ordinal);
        return query < 0 ? url : url[..query];
    }

    /// <summary>Whether the program may be saved now: its link works, the site allows downloading
    /// it, and saving is on (asked again when the queued download starts).</summary>
    /// <param name="config">The settings.</param>
    /// <param name="link">The link's id.</param>
    /// <param name="program">The program's key.</param>
    /// <returns>Whether it may.</returns>
    public bool MaySave(PluginConfiguration config, string link, string program)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.ShareLinkSaving && Find(config, link, program) is { Program.CanDownload: true }
            && LoadStates().GetValueOrDefault(link) is not { Expired: true };
    }

    /// <summary>A program of an active link, from its last listing.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="link">The link's id.</param>
    /// <param name="program">The program's key.</param>
    /// <returns>The link and program, or null.</returns>
    public (ActiveLink Link, SharedProgram Program)? Find(PluginConfiguration config, string link, string program)
    {
        var active = Active(config).FirstOrDefault(l => l.Id == link);
        var found = active is null ? null : Listing(link)?.Programs.FirstOrDefault(p => p.Key == program);
        return active is null || found is null ? null : (active, found);
    }

    /// <summary>A signed address of the program's video (the best the link allows), asked for
    /// afresh once the last one holds less than 45 minutes more.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="link">The link's id.</param>
    /// <param name="program">The program's key.</param>
    /// <param name="cancellationToken">The cancellation.</param>
    /// <returns>The address, or null for a program no active link opens.</returns>
    public async Task<Uri?> SignedAsync(PluginConfiguration config, string link, string program, CancellationToken cancellationToken)
    {
        if (Find(config, link, program) is not { } found || found.Program.Best(found.Link.MaxHeight) is not { } video
            || LoadStates().GetValueOrDefault(link) is { Expired: true })
        {
            return null;
        }

        // By the entry itself: a program whose file changed at a sync gets the new one signed.
        var cacheKey = link + "/" + program + "/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(video.Entry)).AsSpan(0, 8));
        if (_signed.TryGetValue(cacheKey, out var known) && known.ExpiresUtc - DateTime.UtcNow > SignedReuse)
        {
            return known.Url;
        }

        try
        {
            var signed = await Client.SignAsync(found.Link, video, cancellationToken).ConfigureAwait(false);
            _signed[cacheKey] = signed;
            return signed.Url;
        }
        catch (ShareLinkExpiredException)
        {
            MarkExpired(config, found.Link);
            return null;
        }
    }

    /// <summary>Keeps the library's folders as the links open them now.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="serverUrl">The server's own address, for the play addresses.</param>
    /// <param name="assets">For the programs' pictures and subtitles.</param>
    /// <param name="cancellationToken">The cancellation.</param>
    /// <returns>What it did.</returns>
    public async Task<SharedReport> SyncAsync(PluginConfiguration config, string serverUrl, HttpClient assets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(serverUrl);
        await _reconcile.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReconcileAsync(config, serverUrl, assets, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reconcile.Release();
        }
    }

    /// <summary>The links for the settings page (no codes).</summary>
    /// <param name="config">The settings.</param>
    /// <returns>Their status.</returns>
    public SharedStatus Status(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var status = new SharedStatus { Provisioned = Provisioned() };
        var states = LoadStates();
        foreach (var link in Active(config, status.Notes))
        {
            var state = states.GetValueOrDefault(link.Id);
            status.Links.Add(new SharedLinkStatus
            {
                Id = link.Id,
                Label = link.Label,
                Masked = "https://" + ShareLinks.Host + "/" + ShareLinks.MaskedCode,
                MaxHeight = link.MaxHeight,
                State = state is null || state.CheckedUtc is null ? "unchecked" : state.Expired ? "expired" : state.FailingSinceUtc is null ? "ok" : "failing",
                FailingSinceUtc = state?.FailingSinceUtc,
                CheckedUtc = state?.CheckedUtc,
                Programs = state?.Programs ?? 0,
                Error = state?.Error ?? string.Empty,
            });
        }

        return status;
    }

    private async Task<SharedReport> ReconcileAsync(PluginConfiguration config, string serverUrl, HttpClient assets, CancellationToken cancellationToken)
    {
        var report = new SharedReport();
        if (ActiveOrNull(config, report.Notes) is not { } links)
        {
            // Not "no links": the library stays as it is until the file can be read.
            report.Failed.Add("the provisioned file");
            return report;
        }

        _serverUrl = serverUrl.TrimEnd('/');
        report.Links = links.Count;
        var root = Root(config);
        var states = LoadStates();
        foreach (var link in links)
        {
            var state = states.TryGetValue(link.Id, out var s) ? s : states[link.Id] = new ShareLinkState();
            state.CheckedUtc = DateTime.UtcNow;
            var folder = Path.Combine(root, link.Folder);
            try
            {
                var listing = await Client.ListAsync(link, cancellationToken).ConfigureAwait(false);
                var document = new FeedDocument();
                foreach (var program in listing.Programs)
                {
                    var item = new FeedItem
                    {
                        Id = program.Key,
                        Title = program.Title,
                        Overview = program.Overview,
                        Collection = program.Collection,
                        Published = program.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                        Duration = program.Seconds,
                        Image = program.Image,
                        Video = PlayUrl(serverUrl, link.Id, program.Key),
                    };
                    foreach (var subtitle in program.Subtitles.Where(t => !HasSubtitle(folder, program, t.Language)))
                    {
                        item.Subtitles[subtitle.Language] = await Client.SubtitleUrlAsync(link, subtitle, cancellationToken).ConfigureAwait(false);
                    }

                    document.Items.Add(item);
                }

                SaveListing(link.Id, listing);
                var written = await new FeedSync(assets, folder).RunAsync(document, cancellationToken).ConfigureAwait(false);
                report.Notes.AddRange(written.Notes.Select(n => $"{link.Label}: {n}"));
                report.Programs += listing.Programs.Count;
                state.WorkedUtc = state.CheckedUtc;
                state.FailingSinceUtc = null;
                state.Expired = false;
                state.Error = string.Empty;
                state.Programs = listing.Programs.Count;
            }
            catch (ShareLinkExpiredException e)
            {
                // Nothing of it plays any more: its programs go (the saved ones stay where they are).
                Expire(link, folder, state, e.Message, report.Notes);
                report.Expired.Add(link.Label);
            }
            catch (Exception e) when (e is ShareLinkException or IOException or HttpRequestException or JsonException or UnauthorizedAccessException)
            {
                // Maybe for a while only: the folder stays as it was.
                state.FailingSinceUtc ??= state.CheckedUtc;
                state.Error = ShareLinks.Mask(e is ShareLinkException ? e.Message : e.GetType().Name, link.Code);
                report.Failed.Add(link.Label);
            }
        }

        // The folders and data of links no longer listed.
        var ids = links.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        var folders = links.Select(l => l.Folder).ToHashSet(StringComparer.Ordinal);
        if (Directory.Exists(root))
        {
            foreach (var stale in Directory.EnumerateDirectories(root).Where(d => !folders.Contains(Path.GetFileName(d))).ToList())
            {
                DeleteOurs(stale, report.Notes);
            }
        }

        // Expiries that playing found while this ran.
        foreach (var link in links.Where(l => _expiring.TryRemove(l.Id, out _)))
        {
            var state = states.TryGetValue(link.Id, out var s) ? s : states[link.Id] = new ShareLinkState();
            state.CheckedUtc ??= DateTime.UtcNow;
            Expire(link, Path.Combine(root, link.Folder), state, new ShareLinkExpiredException().Message, report.Notes);
        }

        foreach (var id in states.Keys.Where(k => !ids.Contains(k)).ToList())
        {
            states.Remove(id);
            DeleteListing(id);
        }

        SaveStates(states);
        return report;
    }

    /// <summary>What saving the item at that path means; null for anything but a program of an
    /// active link the site allows to download.</summary>
    /// <param name="config">The settings.</param>
    /// <param name="path">The item's path (a .strm file in a link's folder).</param>
    /// <returns>The save, or null.</returns>
    public SharedSave? SaveOf(PluginConfiguration config, string? path)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (path is null || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
        {
            return null;
        }

        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(Root(config)) + Path.DirectorySeparatorChar;
        if (_serverUrl is not { } server || !full.StartsWith(root, StringComparison.Ordinal) || PlayOf(File.ReadAllText(full).Trim()) is not { } play
            || !MaySave(config, play.Link, play.Program) || Find(config, play.Link, play.Program) is not { } found)
        {
            return null;
        }

        var linkRoot = Path.Combine(root, found.Link.Folder) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(linkRoot, StringComparison.Ordinal))
        {
            return null;
        }

        var folder = Path.GetDirectoryName(full)!;
        var name = Path.GetFileNameWithoutExtension(full);
        var target = Path.Combine(SaveRoot(config), found.Link.Folder, Path.GetRelativePath(linkRoot, folder), name + ".mp4");
        var copies = Directory.EnumerateFiles(folder)
            .Where(f => Path.GetFileName(f) == "folder.jpg"
                        || (Path.GetFileName(f).StartsWith(name + ".", StringComparison.Ordinal)
                            && (f.EndsWith(".nfo", StringComparison.Ordinal) || f.EndsWith(".vtt", StringComparison.Ordinal) || f.EndsWith(".srt", StringComparison.Ordinal))))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
        // The address rebuilt from what was verified (never the file's host); "save" makes the
        // play address ask again whether the program may be saved when the download starts.
        var video = new Uri(PlayUrl(server, play.Link, play.Program) + "&save=1");
        return new SharedSave(found.Link, found.Program, video, target, copies);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Client.Dispose();
        _reconcile.Dispose();
    }

    private static bool HasSubtitle(string folder, SharedProgram program, string language)
    {
        var name = FeedSync.Clean(program.Title);
        var item = Directory.Exists(folder)
            ? Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).FirstOrDefault(d => d.EndsWith(" [" + program.Key + "]", StringComparison.Ordinal))
            : null;
        return item is not null && (File.Exists(Path.Combine(item, $"{name}.{language}.vtt")) || File.Exists(Path.Combine(item, $"{name}.{language}.srt")));
    }

    private string Token(string link, string program)
    {
        var hash = HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes("play:" + link + "/" + program));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private void MarkExpired(PluginConfiguration config, ActiveLink link)
    {
        // A sync that runs now applies it at its end (it would write its older states over it).
        if (!_reconcile.Wait(0))
        {
            _expiring[link.Id] = true;
            return;
        }

        try
        {
            var states = LoadStates();
            var state = states.TryGetValue(link.Id, out var s) ? s : states[link.Id] = new ShareLinkState();
            state.CheckedUtc = DateTime.UtcNow;
            Expire(link, Path.Combine(Root(config), link.Folder), state, new ShareLinkExpiredException().Message, null);
            SaveStates(states);
        }
        finally
        {
            _reconcile.Release();
        }
    }

    // A folder of the library goes only with what the sync writes in it (.strm, NFO, pictures,
    // subtitles): anything else there (someone's own files) keeps it, noted.
    private static void DeleteOurs(string folder, List<string>? notes)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        var foreign = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => !new[] { ".strm", ".nfo", ".jpg", ".vtt", ".srt", ".tmp" }.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Any();
        if (foreign)
        {
            notes?.Add($"{Path.GetFileName(folder)}: holds other files, left in place");
            return;
        }

        Directory.Delete(folder, recursive: true);
    }

    private void Expire(ActiveLink link, string folder, ShareLinkState state, string error, List<string>? notes)
    {
        DeleteOurs(folder, notes);

        DeleteListing(link.Id);
        state.Expired = true;
        state.FailingSinceUtc ??= state.CheckedUtc;
        state.Error = error;
        state.Programs = 0;
    }

    private string ListingPath(string id) => Path.Combine(_data(), "shared", id + ".json");

    private string StatePath() => Path.Combine(_data(), "share-links-state.json");

    private SharedListing? Listing(string id)
    {
        if (_listings.TryGetValue(id, out var known))
        {
            return known;
        }

        var path = ListingPath(id);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var listing = JsonSerializer.Deserialize<SharedListing>(File.ReadAllText(path));
            return listing is null ? null : _listings.GetOrAdd(id, listing);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void SaveListing(string id, SharedListing listing)
    {
        WriteJson(ListingPath(id), listing);
        _listings[id] = listing;
    }

    private void DeleteListing(string id)
    {
        _listings.TryRemove(id, out _);
        foreach (var key in _signed.Keys.Where(k => k.StartsWith(id + "/", StringComparison.Ordinal)).ToList())
        {
            _signed.TryRemove(key, out _);
        }

        if (File.Exists(ListingPath(id)))
        {
            File.Delete(ListingPath(id));
        }
    }

    private Dictionary<string, ShareLinkState> LoadStates()
    {
        try
        {
            return File.Exists(StatePath())
                ? JsonSerializer.Deserialize<Dictionary<string, ShareLinkState>>(File.ReadAllText(StatePath())) ?? new()
                : new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private void SaveStates(Dictionary<string, ShareLinkState> states) => WriteJson(StatePath(), states);

    private void WriteJson<T>(string path, T value)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, Json));
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }

    [GeneratedRegex(@"^(https?://[^/?#]+(?:/[^?#]*)?)/StreamHub/Shared/Play/([0-9a-f]{16})/([A-Za-z0-9-]{1,64})\?t=([0-9a-f]{32})(?:&save=1)?$")]
    private static partial Regex PlayAddress();
}
