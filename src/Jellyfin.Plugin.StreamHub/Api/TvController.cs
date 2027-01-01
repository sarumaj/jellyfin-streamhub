// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Catalog;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>"Play on TV": a catalog title opened in its provider's app on a TV, through tv-bridge,
/// which then watches the TV (where it can) until the app leaves it; the user's question "Did you
/// watch …?" waits here (<see cref="TvSessionStore"/>) until the user answers it.</summary>
[ApiController]
[Route("StreamHub/Tv")]
[Authorize]
public class TvController : CatalogTitleController
{
    /// <summary>How long the main tv-bridge may take to answer its health check before the fallback gets the launch.</summary>
    public static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long a launch may take once sent (the TV waking included), whether or not the
    /// phone that asked still waits: the session is kept either way.</summary>
    public static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How long tv-bridge may take to answer about a watch.</summary>
    public static readonly TimeSpan WatchTimeout = TimeSpan.FromSeconds(4);

    private static readonly JsonSerializerOptions AnswerJson = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _http;

    /// <summary>Initializes a new instance of the <see cref="TvController"/> class.</summary>
    /// <param name="library">Jellyfin's library.</param>
    /// <param name="users">Jellyfin's users.</param>
    /// <param name="http">Jellyfin's HTTP clients.</param>
    public TvController(ILibraryManager library, IUserManager users, IHttpClientFactory http)
        : base(library, users)
    {
        _http = http;
    }

    /// <summary>Gets or sets the sessions (the plugin's data folder; tests set their own).</summary>
    internal TvSessionStore Sessions { get; set; } = TvSessionStore.Default;

    /// <summary>Gets or sets the clock.</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    /// <summary>What a TV of a kind opens for a catalog title: its page (the app as the fallback) or the app.</summary>
    /// <param name="item">The title.</param>
    /// <param name="provider">Its provider.</param>
    /// <param name="kind">android or apple.</param>
    /// <returns>The link and the app, either may be empty.</returns>
    public static (string Link, string App) Target(BaseItem item, Provider provider, string kind)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(provider);
        var app = kind == "apple" ? provider.AppleTvApp : provider.AndroidTvApp;
        var template = item is MediaBrowser.Controller.Entities.Movies.Movie ? provider.MovieUrl : provider.SeriesUrl;
        var link = provider.TvLinks
            && template.Length > 0
            && item.ProviderIds.TryGetValue(StreamHubController.ProviderTitleIdKey, out var id)
            && id.Length > 0
                ? template.Replace("{id}", Uri.EscapeDataString(id), StringComparison.Ordinal)
                : string.Empty;
        return (link, app);
    }

    /// <summary>The tv-bridge a launch goes to: the main one, or the fallback when the main one's
    /// health check does not answer (a tv-bridge at home while the home is offline). The health check
    /// alone has a short limit: a launch itself takes as long as the TV needs to wake.</summary>
    /// <param name="main">The main tv-bridge's address.</param>
    /// <param name="fallback">The fallback's address, or empty.</param>
    /// <param name="healthy">Whether a tv-bridge answers its health check (in <see cref="HealthTimeout"/>).</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>The address to send the launch to.</returns>
    public static async Task<string> ChooseBridge(
        string main, string fallback, Func<string, CancellationToken, Task<bool>> healthy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(healthy);
        if (fallback.Length == 0 || await healthy(main, cancellationToken).ConfigureAwait(false))
        {
            return main;
        }

        return fallback;
    }

    private async Task<bool> Healthy(string bridge, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(HealthTimeout);
        try
        {
            using var response = await _http.CreateClient(NamedClient.Default)
                .GetAsync(new Uri(new Uri(bridge.TrimEnd('/') + "/"), "health"), limit.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Opens a catalog title on a TV.</summary>
    /// <param name="request">The TV and the title.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>{Mode: link or app, Session, Watching: whether tv-bridge watches the TV}; 409 not
    /// paired, 504 the TV does not answer, 502 it refused.</returns>
    [HttpPost("Play")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public async Task<ActionResult> Play([FromBody] PlayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var tv = config.Tvs.FirstOrDefault(t => t.Name == request.Tv);
        if (CallerId() is not { } userId || config.TvBridgeUrl.Length == 0 || tv is null)
        {
            return NotFound("No such TV.");
        }

        var (item, provider, error) = CatalogTitle(request.Item, config);
        if (error is not null || item is null || provider is null)
        {
            return error ?? NotFound();
        }

        if (item.Tags.Contains(CatalogLibrary.TagEnded))
        {
            return StatusCode(StatusCodes.Status410Gone, "No longer offered.");
        }

        var (link, app) = Target(item, provider, tv.Kind);
        if (link.Length == 0 && app.Length == 0)
        {
            return Conflict(string.Create(CultureInfo.InvariantCulture, $"{provider.Name} has no app for {tv.Kind}."));
        }

        var bridge = await ChooseBridge(config.TvBridgeUrl, config.TvBridgeFallbackUrl, Healthy, cancellationToken).ConfigureAwait(false);
        var client = _http.CreateClient(NamedClient.Default);
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(bridge.TrimEnd('/') + "/"), "launch"))
        {
            // watch: tv-bridge watches the TV afterwards where it can (an older one ignores it).
            Content = JsonContent.Create(new { tv = tv.Name, link, app, watch = true }),
        };
        message.Headers.Add("X-TV-Bridge-Token", config.TvBridgeToken);
        // Not the request's cancellation: a phone locked while the TV opens the title still gets its
        // question (the session is kept even when nobody waits for this answer).
        using var limit = new CancellationTokenSource(LaunchTimeout);
        try
        {
            using var response = await client.SendAsync(message, limit.Token).ConfigureAwait(false);
            var answer = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var launched = LaunchAnswer.Parse(answer);
                var session = Sessions.Start(userId, item.Id, tv.Name, bridge, launched.Watch, Now());
                return Ok(new PlayAnswer { Mode = launched.Mode, Session = session.Id, Watching = launched.Watch.Length > 0 });
            }

            // tv-bridge's own answer ({error}) for what the TV did; a refusal of tv-bridge itself
            // (a wrong key, an unknown TV) as 502.
            return response.StatusCode switch
            {
                HttpStatusCode.Conflict or HttpStatusCode.GatewayTimeout or HttpStatusCode.BadGateway
                    => new ContentResult { Content = answer, ContentType = "application/json", StatusCode = (int)response.StatusCode },
                _ => StatusCode(StatusCodes.Status502BadGateway, "tv-bridge: HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)),
            };
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "tv-bridge does not answer.");
        }
    }

    /// <summary>The caller's questions "Did you watch …?" for titles played on a TV: those whose
    /// watch ended (tv-bridge asked, at most every <see cref="TvSessionStore.CheckEvery"/>), and those
    /// without an app seen (asked on returning to Jellyfin, as before). Only the caller's own.</summary>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>The questions, and whether a TV is still watched.</returns>
    [HttpGet("Pending")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<TvPending>> Pending(CancellationToken cancellationToken)
    {
        var pending = new TvPending();
        if (CallerId() is not { } userId)
        {
            return pending;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        foreach (var listed in Sessions.ForUser(userId, Now()))
        {
            var session = listed;
            if (session.NeedsCheck(Now()) && Sessions.ClaimCheck(userId, session.Id, Now()))
            {
                var (answer, known) = await AskWatch(config, session, cancellationToken).ConfigureAwait(false);
                session.Apply(answer, known, Now());
                if (Sessions.Update(session, Now()) is not { } saved)
                {
                    continue;
                }

                session = saved;
            }

            var item = VisibleItem(session.ItemId);
            if (item is null)
            {
                Sessions.Remove(userId, session.Id, Now());
                continue;
            }

            if (!session.Ready(Now()))
            {
                pending.Watching = true;
                continue;
            }

            pending.Questions.Add(new TvQuestion
            {
                Session = session.Id,
                Id = item.Id,
                Type = item.GetType().Name,
                Name = item.Name,
                SeriesId = item switch
                {
                    Series => item.Id,
                    Season season => season.SeriesId,
                    Episode episode => episode.SeriesId,
                    _ => null,
                },
                Ended = session.State == TvSession.Ended,
                Tv = config.Tvs.FirstOrDefault(t => t.Name == session.Tv) is { } tv && tv.Label.Length > 0 ? tv.Label : session.Tv,
            });
            // A watched session without an app seen: still watched, for standby.
            pending.Watching |= session.State == TvSession.Watching && session.Watch.Length > 0;
        }

        return pending;
    }

    /// <summary>Forgets one of the caller's questions (answered or dismissed).</summary>
    /// <param name="id">The session's id.</param>
    /// <returns>204; 404 when the caller has no such session.</returns>
    [HttpDelete("Sessions/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Dismiss([FromRoute] string id)
        => CallerId() is { } userId && Sessions.Remove(userId, id, Now()) ? NoContent() : NotFound();

    /// <summary>tv-bridge's state of a session's watch, from the tv-bridge that launched it (while it
    /// is still configured).</summary>
    /// <returns>Its answer (null when it gave none), and false when it does not know the watch.</returns>
    private async Task<(WatchAnswer? Answer, bool Known)> AskWatch(PluginConfiguration config, TvSession session, CancellationToken cancellationToken)
    {
        if (session.Bridge.Length == 0 || (session.Bridge != config.TvBridgeUrl && session.Bridge != config.TvBridgeFallbackUrl))
        {
            return (null, false);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(WatchTimeout);
        using var message = new HttpRequestMessage(
            HttpMethod.Get, new Uri(new Uri(session.Bridge.TrimEnd('/') + "/"), "watch/" + Uri.EscapeDataString(session.Watch)));
        message.Headers.Add("X-TV-Bridge-Token", config.TvBridgeToken);
        try
        {
            using var response = await _http.CreateClient(NamedClient.Default).SendAsync(message, limit.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (null, false);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, true);
            }

            var body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            return (JsonSerializer.Deserialize<WatchAnswer>(body, AnswerJson), true);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (null, true);
        }
    }
}

/// <summary>tv-bridge's answer to a launch: {mode, watch (its id, where it watches)}.</summary>
internal sealed class LaunchAnswer
{
    public string Mode { get; set; } = "link";

    public string Watch { get; set; } = string.Empty;

    /// <summary>Reads the answer; anything unreadable is a launch without a watch.</summary>
    /// <param name="json">tv-bridge's answer.</param>
    /// <returns>The mode and watch.</returns>
    public static LaunchAnswer Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            string Text(string name) => root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty;
            var mode = Text("mode");
            return new LaunchAnswer { Mode = mode.Length > 0 ? mode : "link", Watch = Text("watch") };
        }
        catch (JsonException)
        {
            return new LaunchAnswer();
        }
    }
}

/// <summary>The answer to a "Play on TV".</summary>
public class PlayAnswer
{
    /// <summary>Gets or sets what opened: link (the title's page) or app (the app alone).</summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>Gets or sets the session's id (for the watched question).</summary>
    public string Session { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether tv-bridge watches the TV.</summary>
    public bool Watching { get; set; }
}

/// <summary>The questions "Did you watch …?" waiting for a user.</summary>
public class TvPending
{
    /// <summary>Gets the questions to ask now.</summary>
    public List<TvQuestion> Questions { get; } = new();

    /// <summary>Gets or sets a value indicating whether a TV is still being watched (ask again later).</summary>
    public bool Watching { get; set; }
}

/// <summary>A question "Did you watch …?" for a title played on a TV.</summary>
public class TvQuestion
{
    /// <summary>Gets or sets the session's id (to dismiss it).</summary>
    public string Session { get; set; } = string.Empty;

    /// <summary>Gets or sets the title's item id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets its type (Movie, Series, Season, Episode).</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Gets or sets its name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets its series' id (series, seasons, episodes), else empty.</summary>
    public Guid? SeriesId { get; set; }

    /// <summary>Gets or sets a value indicating whether tv-bridge saw it end (else: no app seen, asked on return).</summary>
    public bool Ended { get; set; }

    /// <summary>Gets or sets the TV's name.</summary>
    public string Tv { get; set; } = string.Empty;
}

/// <summary>The body of a "Play on TV".</summary>
public class PlayRequest
{
    /// <summary>Gets or sets the TV's name.</summary>
    public string Tv { get; set; } = string.Empty;

    /// <summary>Gets or sets the title's item id.</summary>
    public Guid Item { get; set; }
}
