// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.StreamHub.Sharing;

/// <summary>
/// A share link's program plays from a signed address the site hands out for a few hours, so its
/// .strm file holds the plugin's own play address on this server (which answers with a redirect
/// to a signed one: for Jellyfin's own ffmpeg, and for apps that ask the server for the stream). A
/// client that plays a remote address itself (the web client) gets it from PlaybackInfo, which
/// would be the server's own address, unreachable from elsewhere: this middleware puts the signed
/// address in its place there, asked for at that moment.
/// </summary>
public partial class SharedPlayback : IStartupFilter
{
    /// <summary>Whether a request asks for an item's playback info.</summary>
    /// <param name="method">The request's method.</param>
    /// <param name="path">The request's path.</param>
    /// <returns>True for PlaybackInfo.</returns>
    internal static bool IsPlaybackInfo(string method, string? path)
        => (HttpMethods.IsGet(method) || HttpMethods.IsPost(method)) && path is not null && PlaybackInfo().IsMatch(path);

    /// <summary>The PlaybackInfo answer with the play addresses of share links' programs replaced
    /// by signed ones (one that cannot be signed loses its token: it plays nowhere then, and the
    /// answer gives nobody a lasting address); null where none is in it.</summary>
    /// <param name="json">The answer.</param>
    /// <param name="sign">A signed address for a play address (null: none now).</param>
    /// <returns>The new answer, or null.</returns>
    internal static async Task<string?> RewriteAsync(string json, Func<string, Task<Uri?>> sign)
    {
        if (!json.Contains(ShareLinkService.PlayPrefix, StringComparison.Ordinal) || JsonNode.Parse(json) is not JsonObject root
            || root["MediaSources"] is not JsonArray sources)
        {
            return null;
        }

        var changed = false;
        foreach (var source in sources.OfType<JsonObject>())
        {
            if (source["Path"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && source["Path"]!.GetValue<string>() is { } path
                && path.Contains(ShareLinkService.PlayPrefix, StringComparison.Ordinal))
            {
                Uri? signed;
                try
                {
                    signed = await sign(path).ConfigureAwait(false);
                }
                catch (Exception e) when (e is ShareLinkException or IOException or System.Text.Json.JsonException or System.Net.Http.HttpRequestException)
                {
                    signed = null;
                }

                source["Path"] = signed?.ToString() ?? ShareLinkService.WithoutToken(path);
                changed = true;
            }
        }

        return changed ? root.ToJsonString() : null;
    }

    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(Rewrite);
        next(app);
    };

    [GeneratedRegex(@"/Items/[^/]+/PlaybackInfo/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackInfo();

    /// <summary>The item a request for Jellyfin's own download of an item names.</summary>
    /// <param name="method">The request's method.</param>
    /// <param name="path">The request's path.</param>
    /// <returns>The item's id, or null for another request.</returns>
    internal static Guid? DownloadOf(string method, string? path)
        => HttpMethods.IsGet(method) && path is not null && Download().Match(path) is { Success: true } match
           && Guid.TryParse(match.Groups[1].Value, out var id)
            ? id
            : null;

    [GeneratedRegex(@"/Items/([^/]+)/Download/?$", RegexOptions.IgnoreCase)]
    private static partial Regex Download();

    private static async Task Rewrite(HttpContext context, Func<Task> next)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is not null && DownloadOf(context.Request.Method, context.Request.Path.Value) is { } item)
        {
            await DownloadAsync(context, next, config, item).ConfigureAwait(false);
            return;
        }

        if (config is null || !IsPlaybackInfo(context.Request.Method, context.Request.Path.Value))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Every PlaybackInfo, links or not: an answer with a play address never leaves with its token.
        var links = context.RequestServices.GetRequiredService<ShareLinkService>();

        context.Request.Headers.AcceptEncoding = "identity";
        var original = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        buffer.Position = 0;
        var isJson = context.Response.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? false;
        string? rewritten = null;
        if (context.Response.StatusCode == StatusCodes.Status200OK && isJson)
        {
            using var reader = new StreamReader(buffer, Encoding.UTF8, leaveOpen: true);
            var json = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            try
            {
                rewritten = await RewriteAsync(json, async path => links.PlayOf(path) is { } play
                    ? await links.SignedAsync(config, play.Link, play.Program, context.RequestAborted).ConfigureAwait(false)
                    : null).ConfigureAwait(false);
            }
            catch (System.Text.Json.JsonException)
            {
                // Not the JSON it should be: the answer as it was.
                rewritten = null;
            }

            buffer.Position = 0;
        }

        if (rewritten is null)
        {
            await buffer.CopyToAsync(original, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var body = Encoding.UTF8.GetBytes(rewritten);
        context.Response.Headers.ContentLength = body.Length;
        context.Response.Headers.Remove(HeaderNames.ETag);
        await original.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Jellyfin's own download of a share link's program would hand out its .strm file, which
    /// holds the plugin's play address with its lasting token: every .strm item's download is
    /// guarded, and what Jellyfin answers decides (the file as it is served, wherever it is).
    /// </summary>
    private static async Task DownloadAsync(HttpContext context, Func<Task> next, PluginConfiguration config, Guid id)
    {
        var path = context.RequestServices.GetRequiredService<ILibraryManager>().GetItemById(id)?.Path;
        if (path is null || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var links = context.RequestServices.GetRequiredService<ShareLinkService>();
        await GuardDownloadAsync(context, next, async file =>
        {
            if (links.PlayOf(file.Trim()) is not { } play)
            {
                return (false, null);
            }

            if (!links.MaySave(config, play.Link, play.Program))
            {
                return (true, null);
            }

            try
            {
                return (true, await links.SignedAsync(config, play.Link, play.Program, context.RequestAborted).ConfigureAwait(false));
            }
            catch (Exception e) when (e is ShareLinkException or IOException or System.Text.Json.JsonException or System.Net.Http.HttpRequestException)
            {
                return (true, null);
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Lets Jellyfin answer the download of a .strm file (it checks the user and their right to
    /// download) as a whole, never in ranges. A success with a play address of the plugin's in it
    /// becomes a redirect to a freshly signed address where the program may be saved (saving on,
    /// the site allows it, the link works), else 404; anything else stays as it is.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="next">Jellyfin's answer.</param>
    /// <param name="decide">For the file's text: whether it is a program's play address, and the
    /// signed address (null where it may not be saved).</param>
    /// <returns>The task.</returns>
    internal static async Task GuardDownloadAsync(HttpContext context, Func<Task> next, Func<string, Task<(bool Ours, Uri? Signed)>> decide)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(decide);
        context.Request.Headers.Remove(HeaderNames.Range);
        context.Request.Headers.Remove(HeaderNames.IfRange);
        var original = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var (ours, address) = context.Response.StatusCode is >= 200 and <= 299
            ? await decide(Encoding.UTF8.GetString(buffer.ToArray())).ConfigureAwait(false)
            : (false, null);
        if (!ours)
        {
            buffer.Position = 0;
            await buffer.CopyToAsync(original, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        context.Response.Clear();
        context.Response.Headers.CacheControl = "no-store";
        if (address is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.Redirect(address.ToString());
    }
}

/// <summary>Runs the share links' sync when the settings change their links (labels, qualities, codes).</summary>
public sealed class SharedWatcher : IHostedService
{
    private readonly ITaskManager _tasks;
    private readonly ShareLinkService _links;
    private string _last = string.Empty;

    /// <summary>Initializes a new instance of the <see cref="SharedWatcher"/> class.</summary>
    /// <param name="tasks">Jellyfin's scheduled tasks.</param>
    /// <param name="links">The share links.</param>
    public SharedWatcher(ITaskManager tasks, ShareLinkService links)
    {
        _tasks = tasks;
        _links = links;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            _last = Fingerprint(plugin.Configuration);
            plugin.ConfigurationChanged += Changed;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= Changed;
        }

        return Task.CompletedTask;
    }

    private string Fingerprint(PluginConfiguration config)
        => string.Join('\n', _links.Active(config).Select(l => $"{l.Id}|{l.Folder}|{l.MaxHeight}")) + "\n" + config.ShareLinksLibrary;

    private void Changed(object? sender, BasePluginConfiguration configuration)
    {
        if (configuration is not PluginConfiguration config)
        {
            return;
        }

        var now = Fingerprint(config);
        if (now != _last)
        {
            _last = now;
            _tasks.QueueIfNotRunning<ShareLinkSyncTask>();
        }
    }
}
