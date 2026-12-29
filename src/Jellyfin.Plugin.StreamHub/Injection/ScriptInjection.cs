// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.StreamHub.Injection;

/// <summary>Registers the plugin's services with Jellyfin: the script's injection, the Mediathek's queue, the share links.</summary>
public class ServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddTransient<IStartupFilter, ScriptInjection>();

        // The Mediathek's downloads: one queue, worked off in the background.
        serviceCollection.AddSingleton<Mediathek.MediathekDownloads>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Mediathek.MediathekDownloads>());

        // The share links: their sessions and signed addresses, the PlaybackInfo rewrite, the sync on changes.
        serviceCollection.AddSingleton(_ => Sharing.ShareLinkService.Create());
        serviceCollection.AddTransient<IStartupFilter, Sharing.SharedPlayback>();
        serviceCollection.AddHostedService<Sharing.SharedWatcher>();
    }
}

/// <summary>
/// Adds the plugin's script to the web client's page (its index.html, which the phone apps show
/// too) as it is served: a middleware before Jellyfin's own, so the web client's files stay as
/// they are (a read-only install, a container) and no other plugin is needed.
/// </summary>
public class ScriptInjection : IStartupFilter
{
    /// <summary>The script's address, relative to the web client's page (…/web/).</summary>
    internal const string ScriptPath = "../StreamHub/script.js";

    /// <summary>The script tag the page gets, with the plugin's version against stale caches.</summary>
    /// <param name="version">The plugin's version.</param>
    /// <returns>The tag.</returns>
    internal static string Tag(string version) =>
        $"<script src=\"{ScriptPath}?v={Uri.EscapeDataString(version)}\" defer></script>";

    /// <summary>Whether a request is for the web client's page: …/web/ or …/web/index.html.</summary>
    /// <param name="method">The request's method.</param>
    /// <param name="path">The request's path (a base URL before it allowed).</param>
    /// <returns>True for the page.</returns>
    internal static bool IsPage(string method, string? path)
        => HttpMethods.IsGet(method) && path is not null
           && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));

    /// <summary>The page with the script tag before its body ends (once); other HTML as it is.</summary>
    /// <param name="html">The page.</param>
    /// <param name="version">The plugin's version.</param>
    /// <returns>The page with the tag.</returns>
    internal static string Inject(string html, string version)
    {
        var tag = Tag(version);
        if (html.Contains(ScriptPath, StringComparison.Ordinal))
        {
            return html;
        }

        var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? html : html.Insert(end, tag);
    }

    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(Rewrite);
        next(app);
    };

    private static async Task Rewrite(HttpContext context, Func<Task> next)
    {
        if (!IsPage(context.Request.Method, context.Request.Path.Value))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Uncompressed and whole: a 304 would keep a page from before the plugin (without the script).
        var headers = context.Request.Headers;
        headers.AcceptEncoding = "identity";
        headers.Remove(HeaderNames.IfNoneMatch);
        headers.Remove(HeaderNames.IfModifiedSince);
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
        var isHtml = context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ?? false;
        if (context.Response.StatusCode != StatusCodes.Status200OK || !isHtml)
        {
            await buffer.CopyToAsync(original).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(buffer, Encoding.UTF8);
        var html = await reader.ReadToEndAsync().ConfigureAwait(false);
        var version = typeof(ScriptInjection).Assembly.GetName().Version?.ToString() ?? "0";
        var body = Encoding.UTF8.GetBytes(Inject(html, version));
        context.Response.Headers.ContentLength = body.Length;
        context.Response.Headers.Remove(HeaderNames.ETag);
        context.Response.Headers.Remove(HeaderNames.LastModified);
        context.Response.Headers.CacheControl = "no-cache";
        await original.WriteAsync(body).ConfigureAwait(false);
    }
}
