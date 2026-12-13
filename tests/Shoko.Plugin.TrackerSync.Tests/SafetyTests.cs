// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using Shoko.Abstractions.User.Enums;

namespace Shoko.Plugin.TrackerSync.Tests;

/// <summary>
/// The two safety nets: going live never sends the past, and an unwatch soon
/// after a sent watch undoes it. Both trackers, through the queue, against
/// the fake AniList and MyAnimeList.
/// </summary>
public class SafetyTests
{
    private sealed record World(SyncQueue Queue, ConnectService Connect, FakeAnilist Anilist, FakeMal Mal, FakeShoko Shoko, MemoryStore Store, ManualClock Clock, ListLogger Log)
    {
        public Shoko.Abstractions.User.IUser User => Shoko.User.Object;

        public TrackerSyncUserConfiguration Settings => Store.Get(1);
    }

    private static World Setup(Action<TrackerSyncUserConfiguration> settings, int debounceSeconds = 0)
    {
        var config = MalMake.Config();
        config.DebounceSeconds = debounceSeconds;
        var shoko = new FakeShoko();
        var clock = new ManualClock();
        shoko.Clock = clock;
        var log = new ListLogger();
        var (anilist, anilistFake) = Make.Client();
        var (mal, malFake) = MalMake.Client(clock);
        anilistFake.Now = malFake.Now = () => clock.Now;
        anilistFake.Media[100] = new() { Episodes = 3 };
        malFake.Media[5100] = new() { Episodes = 3 };
        var mappings = new ProviderMappings(new()
        {
            [TrackerIDs.Anilist] = new() { [10] = [MappingTarget.Identity(100)] },
            [TrackerIDs.MyAnimeList] = new() { [10] = [MappingTarget.Identity(5100)] },
        });
        var store = new MemoryStore();
        var own = new TrackerSyncUserConfiguration
        {
            Enabled = true, DryRun = false, AccessToken = FakeAnilist.Token,
            MalEnabled = true, MalDryRun = false, MalAccessToken = FakeMal.Token, MalRefreshToken = FakeMal.RefreshToken, MalTokenExpiresAt = clock.Now + TimeSpan.FromDays(20),
        };
        settings(own);
        store.Data[1] = own;
        var lanes = new[]
        {
            SyncQueue.AnilistLane(Make.Sync(anilist, mappings, config, log), store, () => config, log),
            SyncQueue.MalLane(Make.Sync(mal, mappings, config, log), new MalAccountSource(mal, store, () => config, clock, log)),
        };
        var queue = new SyncQueue(shoko.UserData.Object, shoko.Users.Object, shoko.Metadata.Object, () => config, lanes, clock, log);
        var connect = new ConnectService([anilist, mal], () => config, store, id => id == 1 ? shoko.User.Object : null, clock, log);
        return new(queue, connect, anilistFake, malFake, shoko, store, clock, log);
    }

    private static TrackerSyncUserConfiguration Dry(TrackerSyncUserConfiguration c)
    {
        c.DryRun = true;
        c.MalDryRun = true;
        return c;
    }

    private static void GoLive(World w)
    {
        w.Connect.SetSwitches(w.User, TrackerIDs.Anilist, enabled: true, dryRun: false);
        w.Connect.SetSwitches(w.User, TrackerIDs.MyAnimeList, enabled: true, dryRun: false);
    }

    private static Task Process(World w) => w.Queue.ProcessDueAsync(TestContext.Current.CancellationToken);

    private static void Watch(World w, int episode)
    {
        w.Shoko.Watch(episode);
        w.Queue.OnEpisodeUserDataSaved(null, w.Shoko.Saved(episode));
    }

    private static void Unwatch(World w, int episode)
    {
        w.Shoko.Unwatch(episode);
        w.Queue.OnEpisodeUserDataSaved(null, w.Shoko.Saved(episode, EpisodeUserDataSaveReason.LastPlayedAt));
    }

    private static int Sends(World w) => w.Anilist.Mutations.Count + w.Mal.Patches.Count + w.Mal.Deletes.Count;

    // ---- Live since -------------------------------------------------------

    [Fact]
    public void GoingLive_RecordsLiveSince_LeavingClearsIt()
    {
        var w = Setup(c => Dry(c));
        Assert.Null(w.Settings.LiveSince);

        w.Connect.SetSwitches(w.User, TrackerIDs.Anilist, enabled: true, dryRun: false);
        var first = w.Clock.Now;
        Assert.Equal(first, w.Settings.LiveSince);
        Assert.Null(w.Settings.MalLiveSince);

        // Staying live (for example changing the undo window) keeps the time.
        w.Clock.Now += TimeSpan.FromHours(1);
        w.Connect.SetSwitches(w.User, TrackerIDs.Anilist, enabled: true, dryRun: false, undoWindowMinutes: 30);
        Assert.Equal(first, w.Settings.LiveSince);
        Assert.Equal(30, w.Settings.UndoWindowMinutes);

        w.Connect.SetSwitches(w.User, TrackerIDs.Anilist, enabled: true, dryRun: true);
        Assert.Null(w.Settings.LiveSince);

        w.Clock.Now += TimeSpan.FromHours(1);
        w.Connect.SetSwitches(w.User, TrackerIDs.Anilist, enabled: true, dryRun: false);
        Assert.Equal(w.Clock.Now, w.Settings.LiveSince);

        var anilist = w.Connect.GetConnections(w.User).Single(c => c.Tracker == TrackerIDs.Anilist);
        Assert.Equal(w.Clock.Now, anilist.LiveSince);
        Assert.Equal(30, anilist.UndoWindowMinutes);
        Assert.Equal(TrackerSyncUserConfiguration.DefaultUndoWindowMinutes, w.Connect.GetConnections(w.User).Single(c => c.Tracker == TrackerIDs.MyAnimeList).UndoWindowMinutes);
    }

    [Fact]
    public void UndoWindow_OnlyTheChoices()
    {
        var w = Setup(_ => { });
        Assert.Throws<ConnectException>(() => w.Connect.SetSwitches(w.User, TrackerIDs.MyAnimeList, true, false, undoWindowMinutes: 7));
        w.Connect.SetSwitches(w.User, TrackerIDs.MyAnimeList, true, false, undoWindowMinutes: 0);
        Assert.Equal(0, w.Settings.MalUndoWindowMinutes);
        Assert.Equal(TrackerSyncUserConfiguration.DefaultUndoWindowMinutes, w.Settings.UndoWindowMinutes);
    }

    [Fact]
    public async Task QueuedAtTheSwitch_IsDropped()
    {
        var w = Setup(c => Dry(c), debounceSeconds: 15);
        Watch(w, 11);
        Assert.Equal(1, w.Queue.PendingCount);

        // Dry run goes off while the watch is still gathering.
        w.Clock.Now += TimeSpan.FromSeconds(5);
        GoLive(w);
        w.Clock.Now += TimeSpan.FromSeconds(15);
        await Process(w);

        Assert.Equal(0, w.Queue.PendingCount);
        Assert.Equal(0, Sends(w));
        Assert.Null(w.Anilist.Media[100].Status);
        Assert.Null(w.Mal.Media[5100].Status);
        Assert.Equal(2, w.Log.Lines.Count(l => l.Contains("from before live sync was turned on")));
    }

    [Fact]
    public async Task RetryAcrossTheSwitch_IsDropped()
    {
        var w = Setup(c => Dry(c));
        for (var i = 0; i < AnilistClient.MaxAttempts; i++)
            w.Anilist.Interjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadGateway));
        Watch(w, 11);
        await Process(w);
        Assert.Equal(1, w.Queue.PendingCount);

        w.Clock.Now += TimeSpan.FromMinutes(1);
        GoLive(w);
        w.Clock.Now += SyncQueue.RetryDelay;
        await Process(w);

        Assert.Equal(0, w.Queue.PendingCount);
        Assert.Empty(w.Anilist.Mutations);
        Assert.Null(w.Anilist.Media[100].Status);
        Assert.Contains(w.Log.Lines, l => l.Contains("AniList") && l.Contains("from before live sync was turned on"));
    }

    [Fact]
    public async Task AfterTheSwitch_IsSent()
    {
        var w = Setup(c => Dry(c));
        GoLive(w);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        Watch(w, 11);
        await Process(w);

        Assert.Equal(1, w.Anilist.Media[100].Progress);
        Assert.Equal("CURRENT", w.Anilist.Media[100].Status);
        Assert.Equal(1, w.Mal.Media[5100].Watched);
    }

    [Fact]
    public async Task LiveWithNothingRecorded_RecordsAtTheWatch_AndSends()
    {
        // Live before this version, or switched by the API: the first watch records the time and is sent.
        var w = Setup(_ => { }, debounceSeconds: 15);
        Watch(w, 11);
        Assert.Equal(w.Clock.Now, w.Settings.LiveSince);
        Assert.Equal(w.Clock.Now, w.Settings.MalLiveSince);

        w.Clock.Now += TimeSpan.FromSeconds(16);
        await Process(w);
        Assert.Equal(1, w.Anilist.Media[100].Progress);
        Assert.Equal(1, w.Mal.Media[5100].Watched);
    }

    [Fact]
    public async Task MarkLiveThatThrows_CountsAsLiveNow_SoTheQueuedWatchIsNotSent()
    {
        var w = Setup(_ => { }, debounceSeconds: 15);
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 3 };
        var lane = new TrackerLane(
            Make.Sync(client, new FakeMappings(new() { [10] = [MappingTarget.Identity(100)] }), logger: w.Log),
            _ => true,
            (_, _) => Task.FromResult<TrackerAccount?>(new TrackerAccount(FakeAnilist.Token, DryRun: false, SyncRewatches: false)),
            MarkLive: (_, _) => throw new InvalidOperationException("settings store down"));
        var queue = new SyncQueue(w.Shoko.UserData.Object, w.Shoko.Users.Object, w.Shoko.Metadata.Object, () => new TrackerSyncConfiguration { DebounceSeconds = 15 }, [lane], w.Clock, w.Log);

        w.Shoko.Watch(11);
        queue.OnEpisodeUserDataSaved(null, w.Shoko.Saved(11));
        w.Clock.Now += TimeSpan.FromSeconds(16);
        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);

        Assert.Empty(fake.Mutations);
        Assert.Contains(w.Log.Lines, l => l.Contains("Unable to record when AniList went live"));
        Assert.Contains(w.Log.Lines, l => l.Contains("from before live sync was turned on"));
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public async Task OldWatchReportedAgainAfterTheSwitch_IsDropped()
    {
        var w = Setup(c => Dry(c));
        w.Shoko.Watch(11);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        GoLive(w);
        w.Clock.Now += TimeSpan.FromHours(2);
        // A player reports the same old play again (its last played time is from before the switch).
        w.Queue.OnEpisodeUserDataSaved(null, w.Shoko.Saved(11, EpisodeUserDataSaveReason.PlaybackCount));
        await Process(w);
        Assert.Equal(0, Sends(w));
    }

    [Fact]
    public async Task OwnersCase_DryWatch_Unwatch_GoLive_SendsNothing()
    {
        var w = Setup(c => Dry(c));
        Watch(w, 11);
        await Process(w);
        Assert.Contains(w.Log.Lines, l => l.Contains("Dry run") && l.Contains("would send AniList update"));

        // Shoko's unwatch keeps the play count; it used to read as a watch.
        w.Clock.Now += TimeSpan.FromMinutes(2);
        Unwatch(w, 11);
        await Process(w);
        GoLive(w);

        // Anything that touches the episode afterwards (another unwatch, a player's report) sends nothing.
        w.Clock.Now += TimeSpan.FromMinutes(30);
        w.Queue.OnEpisodeUserDataSaved(null, w.Shoko.Saved(11, EpisodeUserDataSaveReason.LastPlayedAt));
        await Process(w);

        Assert.Equal(0, Sends(w));
        Assert.Null(w.Anilist.Media[100].Status);
        Assert.Null(w.Mal.Media[5100].Status);
    }

    // ---- Rewatch detection -------------------------------------------------

    [Fact]
    public async Task MarkUnmarkMark_OnACompletedEntry_IsNoRewatch()
    {
        var w = Setup(c => { c.SyncRewatches = true; c.UndoWindowMinutes = 0; c.MalUndoWindowMinutes = 0; });
        (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress) = ("COMPLETED", 3);
        (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched) = ("completed", 3);
        Watch(w, 11);
        Unwatch(w, 11);
        Watch(w, 11);
        await Process(w);

        Assert.Equal(0, Sends(w));
        Assert.Equal("COMPLETED", w.Anilist.Media[100].Status);
        Assert.False(w.Mal.Media[5100].Rewatching);
    }

    [Fact]
    public async Task RealRewatchOfEpisode1_StartsTheRewatch()
    {
        var w = Setup(c => c.SyncRewatches = true);
        (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress) = ("COMPLETED", 3);
        (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched) = ("completed", 3);
        foreach (var id in new[] { 11, 12, 13 })
            w.Shoko.Watch(id);
        await Process(w);
        // The plugin has seen episode 1 watched (here: through a sync of the series that sent nothing).
        Watch(w, 12);
        await Process(w);
        Assert.Equal(0, Sends(w));

        w.Clock.Now += TimeSpan.FromDays(30);
        Watch(w, 11);
        await Process(w);

        Assert.Equal(("REPEATING", 1), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.True(w.Mal.Media[5100].Rewatching);
    }

    // ---- Undo -------------------------------------------------------------

    [Fact]
    public async Task Created_ThenUnwatchedInTheWindow_IsDeleted()
    {
        var w = Setup(_ => { });
        Watch(w, 11);
        await Process(w);
        Assert.Equal("CURRENT", w.Anilist.Media[100].Status);
        Assert.Equal("watching", w.Mal.Media[5100].Status);

        w.Clock.Now += TimeSpan.FromMinutes(3);
        Unwatch(w, 11);
        await Process(w);

        Assert.Null(w.Anilist.Media[100].Status);
        Assert.Contains(w.Anilist.Mutations, m => m["query"]!.GetValue<string>().Contains("DeleteMediaListEntry"));
        Assert.Null(w.Mal.Media[5100].Status);
        Assert.Single(w.Mal.Deletes);
        Assert.Equal(0, w.Queue.SentCount);
    }

    [Fact]
    public async Task ExistingEntryAdvanced_ThenUnwatched_IsRestored()
    {
        var w = Setup(_ => { });
        (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress) = ("CURRENT", 1);
        (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched) = ("watching", 1);
        w.Shoko.Watch(11);
        w.Clock.Now += TimeSpan.FromDays(1);

        Watch(w, 12);
        await Process(w);
        Assert.Equal(2, w.Anilist.Media[100].Progress);
        Assert.Equal(2, w.Mal.Media[5100].Watched);

        // The change filled in the empty start dates.
        Assert.False(w.Anilist.Media[100].StartedAt.IsEmpty);
        Assert.NotNull(w.Mal.Media[5100].StartDate);

        w.Clock.Now += TimeSpan.FromMinutes(9);
        Unwatch(w, 12);
        await Process(w);

        Assert.Equal(("CURRENT", 1), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal(("watching", 1), (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched));
        Assert.Empty(w.Mal.Deletes);
        // ...and the undo cleared them again.
        Assert.True(w.Anilist.Media[100].StartedAt.IsEmpty);
        Assert.Null(w.Mal.Media[5100].StartDate);
        Assert.Equal("", w.Mal.Patches[^1].Form["start_date"]);
    }

    [Fact]
    public async Task Undo_PutsBackTheDatesThereWere()
    {
        var w = Setup(_ => { });
        (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress) = ("CURRENT", 2);
        (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched) = ("watching", 2);
        w.Anilist.Media[100].StartedAt = new FuzzyDate(2024, 5, 6);
        w.Mal.Media[5100].StartDate = "2024-05-06";
        w.Shoko.Watch(11);
        w.Shoko.Watch(12);

        Watch(w, 13);
        await Process(w);
        Assert.False(w.Anilist.Media[100].CompletedAt.IsEmpty);
        Assert.NotNull(w.Mal.Media[5100].FinishDate);

        Unwatch(w, 13);
        await Process(w);
        Assert.Equal(new FuzzyDate(2024, 5, 6), w.Anilist.Media[100].StartedAt);
        Assert.True(w.Anilist.Media[100].CompletedAt.IsEmpty);
        Assert.Equal("2024-05-06", w.Mal.Media[5100].StartDate);
        Assert.Null(w.Mal.Media[5100].FinishDate);
    }

    [Fact]
    public async Task CompletedByTheWatch_ThenUnwatched_GoesBackToWatching()
    {
        var w = Setup(_ => { });
        (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress) = ("CURRENT", 2);
        w.Mal.Media[5100].Status = "watching";
        w.Mal.Media[5100].Watched = 2;
        w.Shoko.Watch(11);
        w.Shoko.Watch(12);

        Watch(w, 13);
        await Process(w);
        Assert.Equal(("COMPLETED", 3), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal("completed", w.Mal.Media[5100].Status);

        Unwatch(w, 13);
        await Process(w);
        Assert.Equal(("CURRENT", 2), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal(("watching", 2), (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched));
    }

    [Fact]
    public async Task OutsideTheWindow_NothingChanges()
    {
        var w = Setup(_ => { });
        Watch(w, 11);
        await Process(w);
        var sends = Sends(w);

        w.Clock.Now += TimeSpan.FromMinutes(11);
        Unwatch(w, 11);
        await Process(w);

        Assert.Equal(sends, Sends(w));
        Assert.Equal("CURRENT", w.Anilist.Media[100].Status);
        Assert.Equal("watching", w.Mal.Media[5100].Status);
        Assert.Equal(2, w.Log.Lines.Count(l => l.Contains("outside the 10-minute undo window")));
    }

    [Fact]
    public async Task WindowOff_NothingChanges()
    {
        var w = Setup(c => { c.UndoWindowMinutes = 0; c.MalUndoWindowMinutes = 0; });
        Watch(w, 11);
        await Process(w);
        var sends = Sends(w);

        w.Clock.Now += TimeSpan.FromMinutes(1);
        Unwatch(w, 11);
        await Process(w);

        Assert.Equal(sends, Sends(w));
        Assert.Equal("CURRENT", w.Anilist.Media[100].Status);
        Assert.Equal(2, w.Log.Lines.Count(l => l.Contains("undo window is off")));
    }

    [Fact]
    public async Task TwoEpisodes_UnwatchingOne_RestoresTheStateBeforeThatEpisode()
    {
        var w = Setup(_ => { });
        Watch(w, 11);
        await Process(w);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        Watch(w, 12);
        await Process(w);
        Assert.Equal(2, w.Anilist.Media[100].Progress);

        // Episode 2's change was CURRENT 1 -> CURRENT 2.
        w.Clock.Now += TimeSpan.FromMinutes(1);
        Unwatch(w, 12);
        await Process(w);
        Assert.Equal(("CURRENT", 1), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal(("watching", 1), (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched));

        // Episode 1's change created the entry.
        Unwatch(w, 11);
        await Process(w);
        Assert.Null(w.Anilist.Media[100].Status);
        Assert.Null(w.Mal.Media[5100].Status);
    }

    [Fact]
    public async Task UnwatchingTheFirstOfTwo_UndoesBoth()
    {
        var w = Setup(_ => { });
        Watch(w, 11);
        await Process(w);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        Watch(w, 12);
        await Process(w);

        Unwatch(w, 11);
        await Process(w);
        Assert.Null(w.Anilist.Media[100].Status);
        Assert.Null(w.Mal.Media[5100].Status);
        Assert.Equal(0, w.Queue.SentCount);
    }

    [Fact]
    public async Task Undo_Sticks_UntilShokosWatchedStateChanges()
    {
        var w = Setup(_ => { });
        Watch(w, 11);
        await Process(w);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        Watch(w, 12);
        await Process(w);

        // Unwatching 1 undoes both changes: the entry the plugin added is deleted; 2 stays watched in Shoko.
        Unwatch(w, 11);
        await Process(w);
        Assert.Null(w.Anilist.Media[100].Status);
        Assert.Null(w.Mal.Media[5100].Status);
        var sends = Sends(w);

        // A player reports episode 2 again: nothing changed in Shoko, so nothing is sent again.
        w.Clock.Now += TimeSpan.FromMinutes(1);
        w.Queue.OnEpisodeUserDataSaved(null, w.Shoko.Saved(12, EpisodeUserDataSaveReason.PlaybackCount));
        await Process(w);
        Assert.Equal(sends, Sends(w));
        Assert.Null(w.Anilist.Media[100].Status);
        Assert.Equal(2, w.Log.Lines.Count(l => l.Contains("the plugin undid its change")));

        // Watching 1 again is a change: it is sent.
        Watch(w, 11);
        await Process(w);
        Assert.Equal(("CURRENT", 2), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal(2, w.Mal.Media[5100].Watched);
    }

    [Fact]
    public async Task ChangedOnTheTrackerSince_IsLeftAlone()
    {
        var w = Setup(_ => { });
        Watch(w, 11);
        await Process(w);
        // The user moved AniList on by hand in the meantime.
        w.Anilist.Media[100].Progress = 3;

        Unwatch(w, 11);
        await Process(w);

        Assert.Equal(("CURRENT", 3), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.DoesNotContain(w.Anilist.Mutations, m => m["query"]!.GetValue<string>().Contains("DeleteMediaListEntry"));
        Assert.Contains(w.Log.Lines, l => l.Contains("left alone"));
        Assert.Null(w.Mal.Media[5100].Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddedEntry_ScoredOrAnnotatedSince_IsNeverDeleted(bool score)
    {
        var w = Setup(_ => { });
        Watch(w, 11);
        await Process(w);
        if (score)
            (w.Anilist.Media[100].Score, w.Mal.Media[5100].Score) = (8.5, 8);
        else
            (w.Anilist.Media[100].Notes, w.Mal.Media[5100].Comments) = ("with friends", "with friends");

        w.Clock.Now += TimeSpan.FromMinutes(2);
        Unwatch(w, 11);
        await Process(w);

        Assert.Equal(("CURRENT", 1), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal(("watching", 1), (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched));
        Assert.Empty(w.Mal.Deletes);
        Assert.Equal(2, w.Log.Lines.Count(l => l.Contains("has a score or notes")));
    }

    [Fact]
    public async Task ADateChangedOnTheTrackerSince_IsLeftAlone()
    {
        var w = Setup(_ => { });
        Watch(w, 11);
        await Process(w);
        w.Anilist.Media[100].StartedAt = new FuzzyDate(2026, 1, 2);
        w.Mal.Media[5100].StartDate = "2026-01-02";

        Unwatch(w, 11);
        await Process(w);

        Assert.Equal(("CURRENT", new FuzzyDate(2026, 1, 2)), (w.Anilist.Media[100].Status, w.Anilist.Media[100].StartedAt));
        Assert.Equal("2026-01-02", w.Mal.Media[5100].StartDate);
    }

    [Fact]
    public async Task WatchedAgainBeforeTheUndoRan_NothingIsUndone()
    {
        var w = Setup(_ => { });
        Watch(w, 11);
        await Process(w);
        var sends = Sends(w);

        w.Clock.Now += TimeSpan.FromMinutes(1);
        Unwatch(w, 11);
        Watch(w, 11);
        await Process(w);

        Assert.Equal(sends, Sends(w));
        Assert.Equal(("CURRENT", 1), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal(0, w.Queue.PendingCount);
    }

    [Fact]
    public async Task WatchedAgainByAnImport_WhileAFailedUndoWaits_NothingIsUndone()
    {
        var w = Setup(c => c.MalEnabled = false);
        Watch(w, 11);
        await Process(w);
        for (var i = 0; i < AnilistClient.MaxAttempts; i++)
            w.Anilist.Interjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadGateway));
        Unwatch(w, 11);
        await Process(w);
        Assert.Equal(1, w.Queue.PendingCount);

        // No event the plugin acts on tells of this one.
        w.Shoko.Watch(11);
        w.Clock.Now += SyncQueue.RetryDelay;
        await Process(w);

        Assert.Equal(("CURRENT", 1), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Contains(w.Log.Lines, l => l.Contains("watched again since"));
    }

    [Fact]
    public async Task DryRun_LogsTheWouldUndo()
    {
        var w = Setup(c => Dry(c));
        Watch(w, 11);
        await Process(w);
        Unwatch(w, 11);
        await Process(w);

        Assert.Equal(0, Sends(w));
        Assert.Equal(2, w.Log.Lines.Count(l => l.Contains("Dry run") && l.Contains("would undo") && l.Contains("delete the list entry it added")));
    }

    [Fact]
    public async Task UnwatchWithNothingSent_IsLogged()
    {
        var w = Setup(_ => { });
        w.Shoko.Watch(11);
        Unwatch(w, 11);
        await Process(w);
        Assert.Equal(0, Sends(w));
        Assert.Equal(2, w.Log.Lines.Count(l => l.Contains("sent nothing")));
    }

    // ---- Undo of a group ----------------------------------------------------

    [Fact]
    public async Task UnwatchingTheLastOfAGroup_KeepsTheEpisodesStillWatched()
    {
        var w = Setup(_ => { }, debounceSeconds: 30);
        foreach (var episode in new[] { 11, 12, 13 })
            Watch(w, episode);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Assert.Equal(("COMPLETED", 3), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal(("completed", 3), (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched));
        var started = w.Anilist.Media[100].StartedAt;

        foreach (var (episode, left) in new[] { (13, 2), (12, 1) })
        {
            Unwatch(w, episode);
            w.Clock.Now += TimeSpan.FromMinutes(1);
            await Process(w);
            Assert.Equal(("CURRENT", left), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
            Assert.Equal(("watching", left), (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched));
        }

        Assert.Equal((started, true), (w.Anilist.Media[100].StartedAt, w.Anilist.Media[100].CompletedAt.IsEmpty));
        Assert.Null(w.Mal.Media[5100].FinishDate);

        // With the last one gone too, so is the entry the plugin added.
        Unwatch(w, 11);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Assert.Null(w.Anilist.Media[100].Status);
        Assert.Null(w.Mal.Media[5100].Status);
        Assert.Equal(0, w.Queue.SentCount);
    }

    [Fact]
    public async Task UnwatchingInTheMiddleOfAGroup_KeepsTheOnesBefore_OnAnEntryThatWasThere()
    {
        var w = Setup(_ => { }, debounceSeconds: 30);
        w.Anilist.Media[100] = new() { Episodes = 3, Status = "PLANNING" };
        w.Mal.Media[5100] = new() { Episodes = 3, Status = "plan_to_watch" };
        foreach (var episode in new[] { 11, 12, 13 })
            Watch(w, episode);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Assert.Equal("COMPLETED", w.Anilist.Media[100].Status);

        Unwatch(w, 12);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Assert.Equal(("CURRENT", 1), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal(("watching", 1), (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched));

        // Nothing of the group is left: the entry is as it was.
        Unwatch(w, 11);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Assert.Equal(("PLANNING", 0), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        Assert.Equal(("plan_to_watch", 0), (w.Mal.Media[5100].Status, w.Mal.Media[5100].Watched));
        Assert.Empty(w.Mal.Deletes);
    }

    [Fact]
    public async Task AGroupUndoneInPart_ThenChangedOnTheSite_IsLeftAlone()
    {
        var w = Setup(c => c.MalEnabled = false, debounceSeconds: 30);
        foreach (var episode in new[] { 11, 12, 13 })
            Watch(w, episode);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Unwatch(w, 13);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Assert.Equal(("CURRENT", 2), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));

        w.Anilist.Media[100].Progress = 3;
        Unwatch(w, 12);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Assert.Equal(("CURRENT", 3), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
    }

    [Fact]
    public async Task UnwatchingTheLastOfARewatchedGroup_GoesOnWithTheRewatch()
    {
        var w = Setup(c => { c.SyncRewatches = true; c.MalEnabled = false; }, debounceSeconds: 30);
        async Task Group(params int[] episodes)
        {
            foreach (var episode in episodes)
                Watch(w, episode);
            w.Clock.Now += TimeSpan.FromMinutes(1);
            await Process(w);
            w.Clock.Now += TimeSpan.FromHours(4);
        }

        await Group(11, 12, 13);
        await Group(11);
        Assert.Equal(("REPEATING", 1), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress));
        foreach (var episode in new[] { 12, 13 })
            Watch(w, episode);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Assert.Equal(("COMPLETED", 1), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Repeat));

        Unwatch(w, 13);
        w.Clock.Now += TimeSpan.FromMinutes(1);
        await Process(w);
        Assert.Equal(("REPEATING", 2, 0), (w.Anilist.Media[100].Status, w.Anilist.Media[100].Progress, w.Anilist.Media[100].Repeat));
    }
}
