// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jellyfin.Plugin.StreamHub.Api;

/// <summary>
/// A "Play on TV" of one user: the title, the TV, and tv-bridge's watch of it, until the user
/// answers "Did you watch …?". It belongs to the user who started it and is only ever looked up
/// with that user's id.
/// </summary>
public class TvSession
{
    /// <summary>The state while tv-bridge sees the title's app on the TV, or cannot tell.</summary>
    public const string Watching = "watching";

    /// <summary>The state once the app left the TV, the TV slept, or the watch ended otherwise.</summary>
    public const string Ended = "ended";

    /// <summary>Gets or sets its id (random, for the web script).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the user who started it.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the title's item id.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets the TV's name.</summary>
    public string Tv { get; set; } = string.Empty;

    /// <summary>Gets or sets the tv-bridge that launched it (and watches it).</summary>
    public string Bridge { get; set; } = string.Empty;

    /// <summary>Gets or sets tv-bridge's watch id; empty: not watched (the question on return).</summary>
    public string Watch { get; set; } = string.Empty;

    /// <summary>Gets or sets its state: <see cref="Watching"/> or <see cref="Ended"/>.</summary>
    public string State { get; set; } = Watching;

    /// <summary>Gets or sets why it ended (tv-bridge's reason: app, standby, lost, timeout, replaced).</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether tv-bridge sees the TV's app (then "watching" means the title is on).</summary>
    public bool SeesApp { get; set; }

    /// <summary>Gets or sets when it started (UTC).</summary>
    public DateTime Started { get; set; }

    /// <summary>Gets or sets when tv-bridge was last asked about it (UTC).</summary>
    public DateTime Checked { get; set; }

    /// <summary>Whether tv-bridge should be asked about it now.</summary>
    /// <param name="now">The time.</param>
    /// <returns>True for a watched session still running, last asked <see cref="TvSessionStore.CheckEvery"/> ago.</returns>
    public bool NeedsCheck(DateTime now)
        => Watch.Length > 0 && State == Watching && now - Checked >= TvSessionStore.CheckEvery;

    /// <summary>Takes tv-bridge's answer about the watch.</summary>
    /// <param name="answer">Its answer; null when it had none.</param>
    /// <param name="known">False when tv-bridge does not know the watch (restarted): the question is asked.</param>
    /// <param name="now">The time.</param>
    public void Apply(WatchAnswer? answer, bool known, DateTime now)
    {
        Checked = now;
        if (!known)
        {
            (State, Reason, SeesApp) = (Ended, "lost", false);
        }
        else if (answer is not null)
        {
            State = answer.State == Ended ? Ended : Watching;
            Reason = answer.Reason ?? string.Empty;
            SeesApp = answer.App;
        }

        // tv-bridge unreachable (or silent) for longer than any watch lasts: asked anyway.
        if (State == Watching && now - Started >= TvSessionStore.WatchLimit)
        {
            (State, Reason, SeesApp) = (Ended, "timeout", false);
        }
    }

    /// <summary>Whether to ask about it now: once it ended; without an app seen (or without a watch),
    /// as before the watch, after <see cref="TvSessionStore.ReturnMin"/> (the script asks these on
    /// returning to Jellyfin only).</summary>
    /// <param name="now">The time.</param>
    /// <returns>Whether it is a question now.</returns>
    public bool Ready(DateTime now)
        => State == Ended || (!SeesApp && now - Started >= TvSessionStore.ReturnMin);
}

/// <summary>tv-bridge's answer about a watch (GET /watch/{id}).</summary>
public class WatchAnswer
{
    /// <summary>Gets or sets watching or ended.</summary>
    public string State { get; set; } = TvSession.Watching;

    /// <summary>Gets or sets why it ended.</summary>
    public string? Reason { get; set; }

    /// <summary>Gets or sets a value indicating whether tv-bridge sees the TV's app.</summary>
    public bool App { get; set; }
}

/// <summary>
/// The TV sessions (tv-sessions.json in the plugin's data folder): one per user at a time (a new
/// "Play on TV" replaces the user's last), forgotten after <see cref="MaxAge"/> or once answered.
/// Every read and change names the user.
/// </summary>
public class TvSessionStore
{
    /// <summary>How long a question is kept (as the script's own handoffs: a day).</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>The longest a watch is waited for (tv-bridge's own limit is 4 hours by default).</summary>
    public static readonly TimeSpan WatchLimit = TimeSpan.FromHours(6);

    /// <summary>Back sooner than this: probably the app did not open (as the script's handoffs).</summary>
    public static readonly TimeSpan ReturnMin = TimeSpan.FromSeconds(20);

    /// <summary>How often tv-bridge is asked about a watch, however often the script polls.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly object Lock = new();
    private readonly string _path;

    /// <summary>Initializes a new instance of the <see cref="TvSessionStore"/> class.</summary>
    /// <param name="path">The file.</param>
    public TvSessionStore(string path)
    {
        _path = path;
    }

    /// <summary>Gets the store in the plugin's data folder.</summary>
    public static TvSessionStore Default
        => new(Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "tv-sessions.json"));

    /// <summary>Records a new session of a user, replacing the user's earlier ones.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="itemId">The title.</param>
    /// <param name="tv">The TV.</param>
    /// <param name="bridge">The tv-bridge that launched it.</param>
    /// <param name="watch">tv-bridge's watch id, or empty.</param>
    /// <param name="now">The time.</param>
    /// <returns>The session.</returns>
    public TvSession Start(Guid userId, Guid itemId, string tv, string bridge, string watch, DateTime now)
    {
        var session = new TvSession
        {
            Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            UserId = userId,
            ItemId = itemId,
            Tv = tv,
            Bridge = bridge,
            Watch = watch,
            // Seen as watching the app until tv-bridge says otherwise; without a watch, asked on return.
            SeesApp = watch.Length > 0,
            Started = now,
            Checked = now,
        };
        Change(all => all.RemoveAll(s => s.UserId == userId), now, session);
        return session;
    }

    /// <summary>A user's sessions.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="now">The time.</param>
    /// <returns>Copies of them: changes are saved through <see cref="Update"/>.</returns>
    public List<TvSession> ForUser(Guid userId, DateTime now)
    {
        lock (Lock)
        {
            return Load().Where(s => s.UserId == userId && now - s.Started < MaxAge).ToList();
        }
    }

    /// <summary>Claims the check of a session with tv-bridge: one caller at a time, at most every
    /// <see cref="CheckEvery"/>, however many of the user's devices ask.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="id">The session's id.</param>
    /// <param name="now">The time.</param>
    /// <returns>Whether this caller checks it now.</returns>
    public bool ClaimCheck(Guid userId, string id, DateTime now)
    {
        var claimed = false;
        Change(
            all =>
            {
                if (all.Find(s => s.Id == id && s.UserId == userId) is { } stored && stored.NeedsCheck(now))
                {
                    stored.Checked = now;
                    claimed = true;
                }
            },
            now);
        return claimed;
    }

    /// <summary>Saves a changed session, if it is still there (and the user's). An ended session
    /// stays ended (a slower answer of an earlier check does not bring it back).</summary>
    /// <param name="session">The session.</param>
    /// <param name="now">The time.</param>
    /// <returns>The session as saved, or null when it is gone (answered, replaced).</returns>
    public TvSession? Update(TvSession session, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(session);
        TvSession? saved = null;
        Change(
            all =>
            {
                var index = all.FindIndex(s => s.Id == session.Id && s.UserId == session.UserId);
                if (index >= 0)
                {
                    saved = all[index].State == TvSession.Ended ? all[index] : session;
                    all[index] = saved;
                }
            },
            now);
        return saved;
    }

    /// <summary>Forgets a user's session (answered or dismissed).</summary>
    /// <param name="userId">The user.</param>
    /// <param name="id">The session's id.</param>
    /// <param name="now">The time.</param>
    /// <returns>Whether the user had it.</returns>
    public bool Remove(Guid userId, string id, DateTime now)
    {
        var removed = false;
        Change(all => removed = all.RemoveAll(s => s.Id == id && s.UserId == userId) > 0, now);
        return removed;
    }

    private void Change(Action<List<TvSession>> change, DateTime now, TvSession? add = null)
    {
        lock (Lock)
        {
            var all = Load();
            change(all);
            all.RemoveAll(s => now - s.Started >= MaxAge);
            if (add is not null)
            {
                all.Add(add);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(all, Json));
            File.Move(temporary, _path, overwrite: true);
        }
    }

    private List<TvSession> Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<List<TvSession>>(File.ReadAllText(_path)) ?? new()
                : new();
        }
        catch (JsonException)
        {
            return new();
        }
    }
}
