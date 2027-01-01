// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using Jellyfin.Plugin.StreamHub.Api;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

/// <summary>The TV sessions: each user's own (never another's), the question once the watch ended
/// or, without an app seen, on return, and tv-bridge's answers.</summary>
public sealed class TvSessionTests : IDisposable
{
    private static readonly DateTime T0 = new(2027, 1, 1, 20, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Alice = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid Bob = Guid.Parse("b0000000-0000-0000-0000-000000000002");
    private static readonly Guid Film = Guid.Parse("f0000000-0000-0000-0000-000000000003");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "streamhub-tv-" + Guid.NewGuid().ToString("N"));

    private TvSessionStore Store() => new(Path.Combine(_dir, "tv-sessions.json"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public void ASessionIsOnlyEverTheUsersOwn()
    {
        var store = Store();
        var alices = store.Start(Alice, Film, "box", "http://tv-bridge:8080", "w1", T0);
        var bobs = store.Start(Bob, Film, "box", "http://tv-bridge:8080", "w2", T0);

        Assert.Equal(new[] { alices.Id }, store.ForUser(Alice, T0).ConvertAll(s => s.Id));
        Assert.Equal(new[] { bobs.Id }, store.ForUser(Bob, T0).ConvertAll(s => s.Id));
        Assert.False(store.Remove(Bob, alices.Id, T0), "Bob cannot dismiss Alice's question");
        Assert.Single(store.ForUser(Alice, T0));

        // An update naming another user changes nothing.
        var forged = store.ForUser(Alice, T0)[0];
        forged.UserId = Bob;
        forged.State = TvSession.Ended;
        store.Update(forged, T0);
        Assert.Equal(TvSession.Watching, store.ForUser(Alice, T0)[0].State);
        Assert.Equal(bobs.Id, Assert.Single(store.ForUser(Bob, T0)).Id);

        Assert.True(store.Remove(Alice, alices.Id, T0));
        Assert.Empty(store.ForUser(Alice, T0));
        Assert.Single(store.ForUser(Bob, T0));
    }

    [Fact]
    public void ANewPlayOnTvReplacesTheUsersLastAndOldOnesGo()
    {
        var store = Store();
        var first = store.Start(Alice, Film, "box", "http://b", "w1", T0);
        var second = store.Start(Alice, Film, "living", "http://b", "w2", T0.AddMinutes(1));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(32, second.Id.Length);
        Assert.Equal(second.Id, Assert.Single(store.ForUser(Alice, T0.AddMinutes(1))).Id);
        Assert.Empty(store.ForUser(Alice, T0.AddMinutes(1) + TvSessionStore.MaxAge));
    }

    [Fact]
    public void AWatchedSessionIsAskedOnceItEnded()
    {
        var session = Store().Start(Alice, Film, "box", "http://b", "w1", T0);
        Assert.True(session.SeesApp);
        Assert.False(session.Ready(T0.AddMinutes(30)), "the title is on: no question yet");
        Assert.False(session.NeedsCheck(T0.AddSeconds(5)));
        Assert.True(session.NeedsCheck(T0.AddSeconds(10)));

        session.Apply(new WatchAnswer { State = "watching", App = true }, true, T0.AddMinutes(30));
        Assert.False(session.Ready(T0.AddMinutes(30)));
        session.Apply(new WatchAnswer { State = "ended", Reason = "app", App = true }, true, T0.AddMinutes(90));
        Assert.True(session.Ready(T0.AddMinutes(90)));
        Assert.Equal(("ended", "app"), (session.State, session.Reason));
        Assert.False(session.NeedsCheck(T0.AddHours(3)), "an ended watch is not asked about again");
    }

    [Fact]
    public void WithoutAnAppSeenTheQuestionComesOnReturnAsBefore()
    {
        var unwatched = Store().Start(Alice, Film, "box", "http://b", string.Empty, T0);
        Assert.False(unwatched.SeesApp);
        Assert.False(unwatched.Ready(T0.AddSeconds(19)));
        Assert.True(unwatched.Ready(T0.AddSeconds(20)));
        Assert.False(unwatched.NeedsCheck(T0.AddHours(1)));

        // An Apple TV without AirPlay paired: tv-bridge watches for standby only.
        var powerOnly = Store().Start(Bob, Film, "box", "http://b", "w9", T0);
        powerOnly.Apply(new WatchAnswer { State = "watching", App = false }, true, T0.AddSeconds(10));
        Assert.True(powerOnly.Ready(T0.AddSeconds(30)));
        Assert.Equal(TvSession.Watching, powerOnly.State);
    }

    [Fact]
    public void AWatchTvBridgeForgotOrNeverAnswersIsAskedAnyway()
    {
        var forgotten = Store().Start(Alice, Film, "box", "http://b", "w1", T0);
        forgotten.Apply(null, false, T0.AddMinutes(5));
        Assert.Equal((TvSession.Ended, "lost"), (forgotten.State, forgotten.Reason));

        var silent = Store().Start(Bob, Film, "box", "http://b", "w2", T0);
        silent.Apply(null, true, T0.AddHours(5));
        Assert.Equal(TvSession.Watching, silent.State);
        silent.Apply(null, true, T0 + TvSessionStore.WatchLimit);
        Assert.Equal((TvSession.Ended, "timeout"), (silent.State, silent.Reason));
    }

    [Fact]
    public void OneDeviceAtATimeAsksTvBridgeAndAnEndedSessionStaysEnded()
    {
        var store = Store();
        var session = store.Start(Alice, Film, "box", "http://b", "w1", T0);
        var later = T0 + TvSessionStore.CheckEvery;
        Assert.False(store.ClaimCheck(Bob, session.Id, later), "not Bob's to check");
        Assert.True(store.ClaimCheck(Alice, session.Id, later));
        Assert.False(store.ClaimCheck(Alice, session.Id, later), "the second device waits");

        // Two checks: the ended answer saved first, a slower "watching" one after it.
        var ended = store.ForUser(Alice, later)[0];
        ended.Apply(new WatchAnswer { State = "ended", Reason = "standby" }, true, later);
        Assert.Equal(TvSession.Ended, store.Update(ended, later)?.State);
        var stale = store.ForUser(Alice, later)[0];
        stale.State = TvSession.Watching;
        Assert.Equal(TvSession.Ended, store.Update(stale, later)?.State);
        Assert.Equal(TvSession.Ended, store.ForUser(Alice, later)[0].State);

        // Answered in the meantime: nothing to save, nothing to ask.
        Assert.True(store.Remove(Alice, session.Id, later));
        Assert.Null(store.Update(stale, later));
        Assert.Empty(store.ForUser(Alice, later));
    }

    [Fact]
    public void ABrokenFileIsAnEmptyOne()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "tv-sessions.json"), "{not json");
        var store = Store();
        Assert.Empty(store.ForUser(Alice, T0));
        store.Start(Alice, Film, "box", "http://b", string.Empty, T0);
        Assert.Single(store.ForUser(Alice, T0));
    }

    [Fact]
    public void TvBridgesLaunchAnswerGivesTheModeAndTheWatch()
    {
        var watched = LaunchAnswer.Parse("{\"mode\": \"app\", \"watch\": \"abc\"}");
        Assert.Equal(("app", "abc"), (watched.Mode, watched.Watch));
        var older = LaunchAnswer.Parse("{\"mode\": \"link\"}");
        Assert.Equal(("link", string.Empty), (older.Mode, older.Watch));
        var broken = LaunchAnswer.Parse("not json");
        Assert.Equal(("link", string.Empty), (broken.Mode, broken.Watch));
        Assert.Equal(string.Empty, LaunchAnswer.Parse("[1]").Watch);
    }
}
