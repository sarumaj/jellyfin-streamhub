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

    private static async Task Rewrite(HttpContext context, Func<Task> next)
    {
        var config = Plugin.Instance?.Configuration;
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
