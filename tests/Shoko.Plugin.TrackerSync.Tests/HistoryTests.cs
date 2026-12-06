// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.User;

namespace Shoko.Plugin.TrackerSync.Tests;

/// <summary>
/// A tracker kept in memory: its anime, the user's entries, and every call.
/// Never touches the network.
/// </summary>
internal sealed class FakeTracker(string id = TrackerIDs.Anilist) : ITrackerService
{
    public string Name => id == TrackerIDs.Anilist ? "AniList" : "MyAnimeList";

    public string ID => id;

    public Dictionary<int, TrackerMedia> Anime { get; } = [];

    public List<EntryUpdate> Saves { get; } = [];

    public int ListReads { get; private set; }

    public int MediaReads { get; private set; }

    public int InfoReads { get; private set; }

    /// <summary>Runs before a save is applied; may throw.</summary>
    public Action<EntryUpdate>? BeforeSave { get; set; }

    /// <summary>Runs after a save is applied.</summary>
    public Action<EntryUpdate>? AfterSave { get; set; }

    public void Add(int mediaID, int? episodes, TrackerEntry? entry = null, bool airing = false)
        => Anime[mediaID] = new TrackerMedia(mediaID, episodes, entry, airing);

    public TrackerEntry? Entry(int mediaID) => Anime[mediaID].Entry;

    public Task<TrackerMedia?> GetMediaAsync(string token, int mediaID, CancellationToken cancellationToken)
    {
        MediaReads++;
        return Task.FromResult(Anime.GetValueOrDefault(mediaID));
    }

    public Task<IReadOnlyDictionary<int, TrackerMedia>> GetListAsync(string token, CancellationToken cancellationToken)
    {
        ListReads++;
        return Task.FromResult<IReadOnlyDictionary<int, TrackerMedia>>(Anime.Where(a => a.Value.Entry is not null).ToDictionary());
    }

    public Task<IReadOnlyDictionary<int, TrackerMedia>> GetMediaInfoAsync(string token, IReadOnlyCollection<int> mediaIDs, CancellationToken cancellationToken)
    {
        InfoReads++;
        return Task.FromResult<IReadOnlyDictionary<int, TrackerMedia>>(mediaIDs.Where(Anime.ContainsKey).ToDictionary(i => i, i => Anime[i] with { Entry = null }));
    }

    public Task SaveEntryAsync(string token, EntryUpdate update, CancellationToken cancellationToken)
    {
        BeforeSave?.Invoke(update);
        var media = Anime[update.MediaID];
        var old = media.Entry ?? new TrackerEntry(null, 0, 0, FuzzyDate.None, FuzzyDate.None);
        Anime[update.MediaID] = media with
        {
            Entry = old with
            {
                Status = update.Status ?? old.Status ?? ListStatus.Current,
                Progress = update.Progress ?? old.Progress,
                Repeat = update.Repeat ?? old.Repeat,
                StartedAt = update.StartedAt ?? old.StartedAt,
                CompletedAt = update.CompletedAt ?? old.CompletedAt,
            },
        };
        Saves.Add(update);
        AfterSave?.Invoke(update);
        return Task.CompletedTask;
    }

    public Task DeleteEntryAsync(string token, TrackerMedia media, CancellationToken cancellationToken)
        => throw new InvalidOperationException("History sync never deletes.");
}

internal sealed class FakeHistory : IWatchHistorySource
{
    public List<WatchedSeries> Series { get; } = [];

    public IReadOnlyList<WatchedSeries> Get(IUser user) => Series;

    /// <summary>A series with regular episodes watched, each on its own day of 2019.</summary>
    public void Add(int seriesID, string name, int anidbID, params int[] watched)
        => Series.Add(new WatchedSeries(seriesID, name, anidbID, [], watched.ToDictionary(n => n, n => (DateTime?)new DateTime(2019, 4, n)), new Dictionary<int, DateTime?>()));
}

public class HistoryTests
{
    private sealed class World
    {
        public required FakeTracker Tracker { get; init; }
        public required FakeHistory History { get; init; }
        public required HistorySync Sync { get; init; }
        public required PluginStateStore State { get; init; }
        public required TrackerLane Lane { get; init; }
        public required ListLogger Log { get; init; }
        public IUser User { get; } = MalMake.User(1, "alice");
        public TrackerAccount Account { get; set; } = new("token", DryRun: false, SyncRewatches: false);
        public bool Active { get; set; } = true;

        public async Task<HistoryReport> PreviewAsync()
        {
            Sync.StartPreview(User, Tracker.ID);
            await Sync.Running(User, Tracker.ID)!;
            return Sync.Get(User, Tracker.ID);
        }

        public async Task<HistoryReport> SendAsync()
        {
            Sync.StartSend(User, Tracker.ID);
            await Sync.Running(User, Tracker.ID)!;
            return Sync.Get(User, Tracker.ID);
        }

        public HistoryItem Item(int anidbID) => Sync.Get(User, Tracker.ID).Items.Single(i => i.AnidbID == anidbID);
    }

    // AniDB 100 -> media 1000 (12 episodes), AniDB 200 -> 2000 (24), AniDB 300 -> 3000 (10).
    private static readonly Dictionary<int, IReadOnlyList<MappingTarget>> Mappings = new()
    {
        [100] = [MappingTarget.Identity(1000)],
        [200] = [MappingTarget.Identity(2000)],
        [300] = [MappingTarget.Identity(3000)],
    };

    private static World Setup(PluginStateStore? state = null, FakeTracker? tracker = null, FakeHistory? history = null)
    {
        tracker ??= new FakeTracker();
        history ??= new FakeHistory();
        state ??= PluginStateStore.InMemory(new ListLogger());
        var log = new ListLogger();
        var mappings = new ProviderMappings(new() { [tracker.ID] = Mappings });
        World? world = null;
        var lane = new TrackerLane(
            Make.Sync(tracker, mappings),
            _ => world!.Active,
            (_, _) => Task.FromResult<TrackerAccount?>(world!.Account));
        world = new World
        {
            Tracker = tracker,
            History = history,
            State = state,
            Lane = lane,
            Log = log,
            Sync = new HistorySync([lane], history, mappings, () => new TrackerSyncConfiguration(), state, new ManualClock(), log),
        };
        return world;
    }

    private static World Library(PluginStateStore? state = null, FakeTracker? tracker = null)
    {
        var w = Setup(state, tracker);
        w.Tracker.Add(1000, 12);
        w.Tracker.Add(2000, 24, new TrackerEntry(ListStatus.Planning, 0, 0, FuzzyDate.None, FuzzyDate.None));
        w.Tracker.Add(3000, 10);
        AddHistory(w);
        return w;
    }

    private static void AddHistory(World w)
    {
        w.History.Add(1, "Alpha", 100, [.. Enumerable.Range(1, 12)]);
        w.History.Add(2, "Beta", 200, 1, 2, 3);
        w.History.Add(3, "Gamma", 300, 1, 2, 3, 4);
    }

    [Fact]
    public async Task Preview_IsADryRun_ListsWhatWouldBeSent_AndSendsNothing()
    {
        var w = Library();
        var report = await w.PreviewAsync();

        Assert.Equal("ready", report.Phase);
        Assert.Empty(w.Tracker.Saves);
        Assert.Equal(3, report.ToSend);

        var alpha = w.Item(100);
        Assert.Equal(HistoryVerdict.ToSend, alpha.Verdict);
        Assert.Equal((1000, "COMPLETED", 12, "2019-04-01", "2019-04-12"), (alpha.MediaID, alpha.Status, alpha.Progress, alpha.StartedAt, alpha.CompletedAt));
        var beta = w.Item(200);
        Assert.Equal(("CURRENT", 3, "2019-04-01", (string?)null), (beta.Status, beta.Progress, beta.StartedAt, beta.CompletedAt));
        Assert.Equal("PLANNING at 0/24", beta.Has);
    }

    [Fact]
    public async Task Preview_ReadsTheListOnce_NotEachAnime()
    {
        var w = Library();
        await w.PreviewAsync();
        Assert.Equal(1, w.Tracker.ListReads);
        Assert.Equal(0, w.Tracker.MediaReads);
        // The two anime not on the list are read together, for their episode counts.
        Assert.Equal(1, w.Tracker.InfoReads);
    }

    [Fact]
    public async Task Preview_WithTheTrackersDryRunOn_Works_ButSendIsRefused()
    {
        var w = Library();
        w.Account = w.Account with { DryRun = true };
        Assert.Equal(3, (await w.PreviewAsync()).ToSend);

        var report = await w.SendAsync();
        Assert.Equal("ready", report.Phase);
        Assert.Contains("Dry run is on", report.Message);
        Assert.Empty(w.Tracker.Saves);
        Assert.Equal(3, report.ToSend);
    }

    [Fact]
    public void Preview_WithSyncOff_IsRefused()
    {
        var w = Library();
        w.Active = false;
        Assert.Throws<ConnectException>(() => w.Sync.StartPreview(w.User, TrackerIDs.Anilist));
        Assert.Throws<ConnectException>(() => w.Sync.StartPreview(w.User, "kitsu"));
    }

    [Fact]
    public void Send_WithoutAPreview_IsRefused()
    {
        var w = Library();
        Assert.Throws<ConnectException>(() => w.Sync.StartSend(w.User, TrackerIDs.Anilist));
    }

    [Fact]
    public async Task AlreadySent_ByThePlugin_IsSkipped_EvenWhenTheTrackerShowsLess()
    {
        var w = Library();
        // A live sync sent Alpha completed; the user lowered it on the site since.
        w.State.RecordSent(1, TrackerIDs.Anilist, 1000, ListStatus.Completed, 12, DateTimeOffset.UtcNow);
        w.Tracker.Add(1000, 12, new TrackerEntry(ListStatus.Current, 4, 0, FuzzyDate.None, FuzzyDate.None));
        // Gamma got progress 2 live, and Shoko has 4 now: that part was not sent.
        w.State.RecordSent(1, TrackerIDs.Anilist, 3000, ListStatus.Current, 2, DateTimeOffset.UtcNow);

        var report = await w.PreviewAsync();
        Assert.Equal(HistoryVerdict.AlreadySent, w.Item(100).Verdict);
        Assert.Equal(HistoryVerdict.ToSend, w.Item(300).Verdict);
        Assert.Equal(1, report.SkippedAlreadySent);

        await w.SendAsync();
        Assert.DoesNotContain(w.Tracker.Saves, s => s.MediaID == 1000);
        Assert.Equal(4, w.Tracker.Entry(3000)!.Progress);
    }

    [Fact]
    public async Task ASeriesWithALiveSyncWaiting_IsSkipped()
    {
        var w = Library();
        w.State.SetJobs([new SavedJob { UserID = 1, SeriesID = 2, EpisodeID = 23, Due = DateTimeOffset.UtcNow }]);
        await w.PreviewAsync();
        var beta = w.Item(200);
        Assert.Equal(HistoryVerdict.AlreadySent, beta.Verdict);
        Assert.Contains("waiting", beta.Reason);
    }

    [Fact]
    public async Task AnUndoneChange_IsNotSentAgain()
    {
        var w = Library();
        // The plugin undid its change to Beta, and Shoko's state is still what it was then.
        w.State.RecordUndo(1, TrackerIDs.Anilist, 2000, 3, "R:1,2,3", new ManualClock().Now);
        await w.PreviewAsync();
        Assert.Equal(HistoryVerdict.AlreadySent, w.Item(200).Verdict);
    }

    [Fact]
    public async Task TrackerAhead_IsSkipped_AndNothingIsLowered()
    {
        var w = Library();
        // Beta is at 8 on the tracker; Shoko only has 1-3.
        w.Tracker.Add(2000, 24, new TrackerEntry(ListStatus.Current, 8, 0, new FuzzyDate(2018, 1, 1), FuzzyDate.None));
        // Gamma is completed there with less progress, Alpha dropped: neither is ever changed.
        w.Tracker.Add(3000, 10, new TrackerEntry(ListStatus.Completed, 2, 0, FuzzyDate.None, FuzzyDate.None));
        w.Tracker.Add(1000, 12, new TrackerEntry(ListStatus.Dropped, 3, 0, FuzzyDate.None, FuzzyDate.None));

        var report = await w.PreviewAsync();
        Assert.Equal(3, report.SkippedTrackerAhead);
        Assert.Equal(0, report.ToSend);
        Assert.Contains("DROPPED", w.Item(100).Reason);
        Assert.Contains("COMPLETED", w.Item(300).Reason);
        Assert.Throws<ConnectException>(() => w.Sync.StartSend(w.User, TrackerIDs.Anilist));
        Assert.Empty(w.Tracker.Saves);
    }

    [Fact]
    public async Task EqualProgress_WithOnlyADateMissing_IsTrackerAhead()
    {
        var w = Library();
        // Same progress and status, no start date: dates alone are never sent.
        w.Tracker.Add(2000, 24, new TrackerEntry(ListStatus.Current, 3, 0, FuzzyDate.None, FuzzyDate.None));
        await w.PreviewAsync();
        Assert.Equal(HistoryVerdict.TrackerAhead, w.Item(200).Verdict);
    }

    [Fact]
    public async Task Send_ReadsEachEntryAgain_AndNeverLowersWhatMovedSinceThePreview()
    {
        var w = Library();
        await w.PreviewAsync();
        // After the preview, Beta went to 10 on the site.
        w.Tracker.Add(2000, 24, new TrackerEntry(ListStatus.Current, 10, 0, FuzzyDate.None, FuzzyDate.None));

        var report = await w.SendAsync();
        Assert.Equal("done", report.Phase);
        Assert.Equal(2, report.Sent);
        Assert.Equal(1, report.SkippedTrackerAhead);
        Assert.Equal(10, w.Tracker.Entry(2000)!.Progress);
        Assert.DoesNotContain(w.Tracker.Saves, s => s.MediaID == 2000);
        Assert.Equal(new TrackerEntry(ListStatus.Completed, 12, 0, new FuzzyDate(2019, 4, 1), new FuzzyDate(2019, 4, 12)), w.Tracker.Entry(1000));
        // Only progress, status and dates: never a score or anything else.
        Assert.All(w.Tracker.Saves, s => Assert.Null(s.Repeat));
    }

    [Fact]
    public async Task Send_RecordsWhatItSent_SoARunAgainSendsNothing()
    {
        var w = Library();
        await w.PreviewAsync();
        await w.SendAsync();
        var saves = w.Tracker.Saves.Count;

        var again = await w.PreviewAsync();
        Assert.Equal(0, again.ToSend);
        Assert.Equal(3, again.SkippedAlreadySent);
        Assert.Equal(saves, w.Tracker.Saves.Count);
    }

    [Fact]
    public async Task Interrupted_ThenRunAgainAfterARestart_ContinuesWithoutResending()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tracker-sync-history-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(folder, "tracker-sync-state.json");
        try
        {
            var tracker = new FakeTracker();
            var w = Library(new PluginStateStore(file, new ListLogger()), tracker);
            await w.PreviewAsync();

            // Shoko stops right after the first update is sent.
            using var stop = new CancellationTokenSource();
            tracker.AfterSave = _ => stop.Cancel();
            var run = new HistorySync.Run(TrackerIDs.Anilist) { Phase = "sending" };
            run.Items.AddRange(w.Sync.Get(w.User, TrackerIDs.Anilist).Items);
            await w.Sync.SendAsync(w.User, w.Lane, run, stop.Token);
            Assert.Equal("stopped", run.Phase);
            Assert.Single(tracker.Saves);
            var first = tracker.Saves[0].MediaID;
            tracker.AfterSave = null;

            // A new plugin instance reads the state file: the sent update is known.
            var after = Setup(new PluginStateStore(file, new ListLogger()), tracker);
            AddHistory(after);
            var preview = await after.PreviewAsync();
            Assert.Equal(HistoryVerdict.AlreadySent, after.Item(first == 1000 ? 100 : first == 2000 ? 200 : 300).Verdict);
            Assert.Equal(2, preview.ToSend);

            var report = await after.SendAsync();
            Assert.Equal(2, report.Sent);
            Assert.Equal(3, tracker.Saves.Count);
            Assert.Equal(3, tracker.Saves.Select(s => s.MediaID).Distinct().Count());
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AFailedUpdate_IsReported_TheRestIsSent_AndSendAgainRetriesIt()
    {
        var w = Library();
        w.Tracker.BeforeSave = u =>
        {
            if (u.MediaID == 3000)
                throw new TrackerException("AniList answered HTTP 500.", isTransient: true);
        };
        await w.PreviewAsync();
        var report = await w.SendAsync();
        Assert.Equal("done", report.Phase);
        Assert.Equal((2, 1, 0), (report.Sent, report.Failed, report.ToSend));
        Assert.Contains("HTTP 500", w.Item(300).Reason);

        w.Tracker.BeforeSave = null;
        report = await w.SendAsync();
        Assert.Equal((3, 0), (report.Sent, report.Failed));
        Assert.Single(w.Tracker.Saves, s => s.MediaID == 3000);
    }

    [Fact]
    public async Task ARefusedToken_StopsTheSend()
    {
        var w = Library();
        await w.PreviewAsync();
        w.Tracker.BeforeSave = _ => throw new TrackerAuthException("AniList refused the access token.");
        var report = await w.SendAsync();
        Assert.Equal("stopped", report.Phase);
        Assert.Contains("Connect again", report.Message);
        Assert.Equal(3, report.ToSend);
    }

    [Fact]
    public async Task ExcludedOrUnmappedOrMissing_AreNotSynced()
    {
        var w = Library();
        w.Account = w.Account with { Excluded = new HashSet<int> { 100 } };
        w.History.Add(4, "Delta", 999, 1, 2);
        w.Tracker.Anime.Remove(3000);
        var report = await w.PreviewAsync();
        Assert.Equal(3, report.NotSynced);
        Assert.Contains("never-sync", w.Item(100).Reason);
        Assert.Contains("no AniList entry", w.Item(999).Reason);
        Assert.Contains("no anime 3000", w.Item(300).Reason);
    }

    [Fact]
    public async Task AnAiringAnime_IsNeverSetCompleted()
    {
        var w = Setup();
        w.Tracker.Add(1000, 12, airing: true);
        w.History.Add(1, "Alpha", 100, [.. Enumerable.Range(1, 12)]);
        await w.PreviewAsync();
        Assert.Equal(("CURRENT", 12), (w.Item(100).Status, w.Item(100).Progress));
    }

    [Fact]
    public async Task APausedEntry_KeepsItsStatus_UnlessTheUserResumes()
    {
        var w = Library();
        w.Tracker.Add(2000, 24, new TrackerEntry(ListStatus.Paused, 1, 0, FuzzyDate.None, FuzzyDate.None));
        await w.PreviewAsync();
        Assert.Equal(((string?)null, 3), (w.Item(200).Status, w.Item(200).Progress));

        w.Account = w.Account with { ResumePausedDropped = true };
        await w.PreviewAsync();
        Assert.Equal(("CURRENT", 3), (w.Item(200).Status, w.Item(200).Progress));
    }

    [Fact]
    public async Task Mal_WorksTheSame()
    {
        var w = Library(tracker: new FakeTracker(TrackerIDs.MyAnimeList));
        var report = await w.PreviewAsync();
        Assert.Equal(3, report.ToSend);
        report = await w.SendAsync();
        Assert.Equal(3, report.Sent);
        Assert.NotNull(w.State.LastSent(1, TrackerIDs.MyAnimeList, 1000));
        Assert.Null(w.State.LastSent(1, TrackerIDs.Anilist, 1000));
    }

    [Fact]
    public async Task AWatchSentLive_IsNotSentAgainByHistory()
    {
        var config = new TrackerSyncConfiguration { DebounceSeconds = 0 };
        var shoko = new FakeShoko();
        var clock = new ManualClock();
        shoko.Clock = clock;
        var (client, anilist) = Make.Client();
        anilist.Media[100] = new() { Episodes = 3 };
        var mappings = new FakeMappings(new() { [10] = [MappingTarget.Identity(100)] });
        var state = PluginStateStore.InMemory(new ListLogger());
        var store = new MemoryStore();
        store.Data[1] = Make.Settings();
        var lane = SyncQueue.AnilistLane(Make.Sync(client, mappings, config), store, () => config, new ListLogger());
        var queue = new SyncQueue(shoko.UserData.Object, shoko.Users.Object, shoko.Metadata.Object, () => config, [lane], clock, new ListLogger(), state);
        shoko.Watch(11);
        shoko.Watch(12);
        queue.OnEpisodeUserDataSaved(null, shoko.Saved(12));
        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, anilist.Media[100].Progress);
        Assert.Equal((ListStatus.Current, 2), state.LastSent(1, TrackerIDs.Anilist, 100));

        // The user then lowers it on the site: history still never sends it again.
        anilist.Media[100].Progress = 1;
        var history = new FakeHistory();
        history.Series.Add(new WatchedSeries(1, "Test Anime", 10, [], new Dictionary<int, DateTime?> { [1] = new DateTime(2026, 11, 28), [2] = new DateTime(2026, 11, 28) }, new Dictionary<int, DateTime?>()));
        var sync = new HistorySync([lane], history, mappings, () => config, state, clock, new ListLogger());
        sync.StartPreview(shoko.User.Object, TrackerIDs.Anilist);
        await sync.Running(shoko.User.Object, TrackerIDs.Anilist)!;
        var report = sync.Get(shoko.User.Object, TrackerIDs.Anilist);
        Assert.Equal((0, 1), (report.ToSend, report.SkippedAlreadySent));
    }

    [Fact]
    public void RecordSent_KeepsTheFurthest()
    {
        var state = PluginStateStore.InMemory(new ListLogger());
        state.RecordSent(1, "anilist", 5, ListStatus.Completed, 12, DateTimeOffset.UtcNow);
        state.RecordSent(1, "anilist", 5, ListStatus.Current, 3, DateTimeOffset.UtcNow);
        Assert.Equal((ListStatus.Completed, 12), state.LastSent(1, "anilist", 5));
        Assert.Null(state.LastSent(2, "anilist", 5));
    }

    [Fact]
    public async Task Endpoints_ForAnotherUser_NeedAnAdmin()
    {
        var w = Library();
        var bob = MalMake.User(2, "bob");
        ControllerFactory make = new(w, bob);

        Assert.IsType<ForbidResult>(make.Controller(admin: false).Preview(TrackerIDs.Anilist, userID: 2).Result);
        var accepted = Assert.IsType<ObjectResult>(make.Controller(admin: true).Preview(TrackerIDs.Anilist, userID: 2).Result);
        Assert.Equal(StatusCodes.Status202Accepted, accepted.StatusCode);
        await w.Sync.Running(bob, TrackerIDs.Anilist)!;
        Assert.Equal("ready", w.Sync.Get(bob, TrackerIDs.Anilist).Phase);
        Assert.Equal("none", w.Sync.Get(w.User, TrackerIDs.Anilist).Phase);

        Assert.IsType<BadRequestObjectResult>(make.Controller(admin: false).Send(TrackerIDs.Anilist).Result);
        Assert.IsType<NotFoundObjectResult>(make.Controller(admin: true).Get(TrackerIDs.Anilist, userID: 99).Result);
    }

    private sealed class ControllerFactory(World w, IUser bob)
    {
        public HistoryController Controller(bool admin)
        {
            var users = new Moq.Mock<Shoko.Abstractions.User.Services.IUserService>();
            var me = new Moq.Mock<IUser>();
            me.Setup(u => u.LocalID).Returns(1);
            me.Setup(u => u.Username).Returns("alice");
            me.Setup(u => u.IsAdmin).Returns(admin);
            users.Setup(u => u.GetUserByID(1)).Returns(me.Object);
            users.Setup(u => u.GetUserByID(2)).Returns(bob);
            var http = new DefaultHttpContext
            {
                User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "1")], "test")),
            };
            return new HistoryController(w.Sync, users.Object) { ControllerContext = new() { HttpContext = http } };
        }
    }
}

public class TrackerListTests
{
    [Fact]
    public async Task Anilist_ReadsTheWholeList_AndSeveralAnimeAtOnce()
    {
        var (client, fake) = Make.Client();
        fake.Media[10] = new FakeAnilist.Anime { Episodes = 12, Status = "COMPLETED", Progress = 12, StartedAt = new FuzzyDate(2019, 4, 1) };
        fake.Media[20] = new FakeAnilist.Anime { Episodes = 24, Status = "CURRENT", Progress = 3, MediaStatus = "RELEASING" };
        fake.Media[30] = new FakeAnilist.Anime { Episodes = 10 };

        var list = await client.GetListAsync(FakeAnilist.Token, TestContext.Current.CancellationToken);
        Assert.Equal([10, 20], list.Keys.Order());
        Assert.Equal(new TrackerEntry(ListStatus.Completed, 12, 0, new FuzzyDate(2019, 4, 1), FuzzyDate.None, list[10].Entry!.ID), list[10].Entry);
        Assert.True(list[20].Airing);
        // The viewer, then one chunk.
        Assert.Equal(2, fake.Requests.Count);

        var info = await ((ITrackerService)client).GetMediaInfoAsync(FakeAnilist.Token, [30, 31], TestContext.Current.CancellationToken);
        Assert.Equal(10, Assert.Single(info).Value.Episodes);
        Assert.Equal(3, fake.Requests.Count);
        Assert.Empty(fake.Mutations);
    }

    [Fact]
    public async Task Mal_ReadsTheWholeList_FollowingItsPages()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[10] = new FakeMal.Anime { Episodes = 12, Status = "completed", Watched = 12, StartDate = "2019-04-01" };
        fake.Media[20] = new FakeMal.Anime { Episodes = 24, Status = "completed", Watched = 3, Rewatching = true, AiringStatus = "currently_airing" };
        fake.Media[30] = new FakeMal.Anime { Episodes = 10 };

        var list = await client.GetListAsync(FakeMal.Token, TestContext.Current.CancellationToken);
        Assert.Equal([10, 20], list.Keys.Order());
        Assert.Equal(new TrackerEntry(ListStatus.Completed, 12, 0, new FuzzyDate(2019, 4, 1), FuzzyDate.None), list[10].Entry);
        Assert.Equal(ListStatus.Repeating, list[20].Entry!.Status);
        Assert.True(list[20].Airing);
        Assert.Equal(2, fake.Requests.Count);
        Assert.Empty(fake.Patches);
    }
}
