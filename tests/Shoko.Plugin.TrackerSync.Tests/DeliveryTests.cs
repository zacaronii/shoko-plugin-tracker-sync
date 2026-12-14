// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;

namespace Shoko.Plugin.TrackerSync.Tests;

/// <summary>
/// No watch gets lost on its way: series split over two entries, long
/// outages, restarts and the files of earlier versions. Both trackers,
/// through the queue, against the fake AniList and MyAnimeList.
/// </summary>
public sealed class DeliveryTests : IDisposable
{
    // AniDB 1-2 are the first entry, 3 is the second; special 1 has an entry of its own.
    private const int First = 100, Second = 101, Special = 102;

    private const int Mal = 5000;

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("tracker-sync-test");

    private readonly FakeShoko _shoko = new();

    private readonly ManualClock _clock = new();

    private readonly MemoryStore _store = new();

    private readonly RecentSyncLog _recent = new();

    private readonly ProviderMappings _mappings;

    private readonly AnilistClient _anilistClient;

    private readonly FakeAnilist _anilist;

    private readonly MalClient _malClient;

    private readonly FakeMal _mal;

    private SyncQueue _queue;

    public DeliveryTests()
    {
        _shoko.Clock = _clock;
        (_anilistClient, _anilist) = Make.Client();
        (_malClient, _mal) = MalMake.Client(_clock);
        _anilist.Now = _mal.Now = () => _clock.Now;
        foreach (var (id, episodes) in new[] { (First, 2), (Second, 1), (Special, 1) })
        {
            _anilist.Media[id] = new() { Episodes = episodes };
            _mal.Media[Mal + id] = new() { Episodes = episodes };
        }

        IReadOnlyList<MappingTarget> Regular(int offset) => [new(offset + First, 1, 2, 1), new(offset + Second, 3, null, 1)];
        IReadOnlyList<MappingTarget> Specials(int offset) => [new(offset + Special, 1, 1, 1) { Scope = EpisodeScope.Special }];
        _mappings = new ProviderMappings(new()
        {
            [TrackerIDs.Anilist] = new() { [10] = Regular(0) },
            [TrackerIDs.MyAnimeList] = new() { [10] = Regular(Mal) },
            ["anilist:S"] = new() { [10] = Specials(0) },
            ["mal:S"] = new() { [10] = Specials(Mal) },
        });
        _store.Data[1] = new()
        {
            Enabled = true, DryRun = false, AccessToken = FakeAnilist.Token,
            MalEnabled = true, MalDryRun = false, MalAccessToken = FakeMal.Token, MalRefreshToken = FakeMal.RefreshToken, MalTokenExpiresAt = _clock.Now + TimeSpan.FromDays(60),
        };
        _queue = Start();
    }

    public void Dispose() => _folder.Delete(recursive: true);

    private string StateFile => Path.Combine(_folder.FullName, "state.json");

    /// <summary>The queue as Shoko builds it when it starts, from what the last one saved.</summary>
    private SyncQueue Start()
    {
        var config = MalMake.Config();
        return _queue = new SyncQueue(_shoko.UserData.Object, _shoko.Users.Object, _shoko.Metadata.Object, () => config,
        [
            SyncQueue.AnilistLane(Make.Sync(_anilistClient, _mappings, config), _store, () => config, NullLogger.Instance),
            SyncQueue.MalLane(Make.Sync(_malClient, _mappings, config), new MalAccountSource(_malClient, _store, () => config, _clock, NullLogger.Instance)),
        ], _clock, NullLogger.Instance, new PluginStateStore(StateFile, NullLogger.Instance), _recent);
    }

    private void Watch(params int[] episodes)
    {
        foreach (var id in episodes)
        {
            _clock.Now += TimeSpan.FromSeconds(1);
            _shoko.Watch(id);
            _queue.OnEpisodeUserDataSaved(null, _shoko.Saved(id));
        }
    }

    private Task Process(TimeSpan later = default)
    {
        _clock.Now += later;
        return _queue.ProcessDueAsync(TestContext.Current.CancellationToken);
    }

    private static void Fail(Queue<Func<HttpResponseMessage>> answers, HttpStatusCode status = HttpStatusCode.BadGateway, int times = AnilistClient.MaxAttempts)
    {
        for (var i = 0; i < times; i++)
            answers.Enqueue(() => new HttpResponseMessage(status));
    }

    private (string?, int) OnAnilist(int media) => (_anilist.Media[media].Status, _anilist.Media[media].Progress);

    private (string?, int) OnMal(int media) => (_mal.Media[Mal + media].Status, _mal.Media[Mal + media].Watched);

    // ---- One series, several entries ---------------------------------------

    [Fact]
    public async Task WholeShowMarkedWatched_UpdatesEveryEntry()
    {
        Watch(11, 12, 13);
        Assert.Equal(1, _queue.PendingCount);
        await Process();

        Assert.Equal(("COMPLETED", 2), OnAnilist(First));
        Assert.Equal(("COMPLETED", 1), OnAnilist(Second));
        Assert.Equal(("completed", 2), OnMal(First));
        Assert.Equal(("completed", 1), OnMal(Second));
        // One update per entry.
        Assert.Equal(2, _anilist.Mutations.Count);
        Assert.Equal(2, _mal.Patches.Count);
    }

    [Fact]
    public async Task FailedWatch_IsNotLostToANewerOne_AndOnlyTheTrackerThatMissedItGetsIt()
    {
        Fail(_mal.Interjections);
        Watch(11, 12);
        await Process();
        Assert.Equal(("COMPLETED", 2), OnAnilist(First));
        Assert.Equal((null, 0), OnMal(First));

        // The user takes the entry off AniList by hand; then watches on, before MyAnimeList's next try.
        (_anilist.Media[First].Status, _anilist.Media[First].Progress) = (null, 0);
        Watch(13);
        await Process();

        Assert.Equal(("completed", 2), OnMal(First));
        Assert.Equal(("completed", 1), OnMal(Second));
        Assert.Equal(("COMPLETED", 1), OnAnilist(Second));
        Assert.Equal((null, 0), OnAnilist(First));
        Assert.Equal(0, _queue.PendingCount);
    }

    [Fact]
    public async Task FailureBetweenTwoEntries_TriesOnlyTheSecondAgain()
    {
        Watch(11, 12, 13);
        // The read and the save of the first entry go through, then the tracker is gone.
        _anilist.Interjections.Enqueue(() => FakeAnilist.Json("""{"data":{"Media":{"id":100,"episodes":2,"status":"FINISHED","mediaListEntry":null}}}"""));
        _anilist.Interjections.Enqueue(() => FakeAnilist.Json("""{"data":{"SaveMediaListEntry":{"id":1}}}"""));
        Fail(_anilist.Interjections);
        await Process();
        Assert.Equal((null, 0), OnAnilist(Second));
        _anilist.Requests.Clear();

        await Process(SyncQueue.RetryDelay);

        Assert.Equal(("COMPLETED", 1), OnAnilist(Second));
        Assert.DoesNotContain(_anilist.Requests, r => r["variables"]!["id"]?.GetValue<int>() == First);
    }

    [Fact]
    public async Task EntryRefusedForGood_DoesNotStopTheOther()
    {
        _store.Data[1].MalEnabled = false;
        _anilist.Interjections.Enqueue(() => FakeAnilist.Json("""{"data":null,"errors":[{"message":"validation","status":400}]}""", HttpStatusCode.BadRequest));
        Watch(11, 12, 13);
        await Process();

        Assert.Equal(("COMPLETED", 1), OnAnilist(Second));
        Assert.Contains(_recent.Get(1), l => l.Result.StartsWith("failed: "));
        Assert.Equal(0, _queue.PendingCount);
    }

    [Fact]
    public async Task UndoOfTheSecondEntrysEpisode_LeavesTheFirstAlone()
    {
        Watch(11, 12, 13);
        await Process();
        _shoko.Unwatch(13);
        _queue.OnEpisodeUserDataSaved(null, _shoko.Saved(13, Shoko.Abstractions.User.Enums.EpisodeUserDataSaveReason.LastPlayedAt));
        await Process();

        Assert.Equal(("COMPLETED", 2), OnAnilist(First));
        Assert.Equal((null, 0), OnAnilist(Second));
        Assert.Equal((null, 0), OnMal(Second));
    }

    [Fact]
    public async Task UnwatchedAgainBeforeItWasSent_SendsNothing()
    {
        Watch(13);
        _shoko.Unwatch(13);
        _queue.OnEpisodeUserDataSaved(null, _shoko.Saved(13, Shoko.Abstractions.User.Enums.EpisodeUserDataSaveReason.LastPlayedAt));
        await Process();
        Assert.Empty(_anilist.Mutations);
        Assert.Empty(_mal.Patches);
        Assert.Equal(0, _queue.PendingCount);
    }

    [Fact]
    public async Task SeriesWithNoEntryYet_GetsEveryEntryOnceTheMappingHasThem_AlsoAfterARestart()
    {
        var mapped = _mappings.For(TrackerIDs.MyAnimeList)[10];
        _mappings.For(TrackerIDs.MyAnimeList).Remove(10);
        Watch(11, 12, 13);
        await Process();
        Assert.Equal((null, 0), OnMal(First));

        _mappings.For(TrackerIDs.MyAnimeList)[10] = mapped;
        Start();
        await Process(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));

        Assert.Equal(("completed", 2), OnMal(First));
        Assert.Equal(("completed", 1), OnMal(Second));
        Assert.Equal(2, _anilist.Mutations.Count);
    }

    // ---- Outages ------------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task OutageOfTwoDays_WithARestart_DoesNotLoseTheWatch(HttpStatusCode status)
    {
        _store.Data[1].MalEnabled = false;
        Fail(_anilist.Interjections, status, 100_000);
        Watch(11, 12, 13);
        var until = _clock.Now + TimeSpan.FromDays(2);
        await Process();
        var requests = _anilist.Requests.Count;
        while (_clock.Now < until)
            await Process(TimeSpan.FromMinutes(1));

        // Growing waits: not a try every five minutes.
        Assert.InRange((_anilist.Requests.Count - requests) / requests, 10, 25);
        // Listed once, not once per try.
        Assert.Single(_recent.Get(1));

        Start();
        _anilist.Interjections.Clear();
        await Process(SyncQueue.MaxRetryDelay);
        Assert.Equal(("COMPLETED", 2), OnAnilist(First));
        Assert.Equal(("COMPLETED", 1), OnAnilist(Second));
        Assert.Equal(0, _queue.PendingCount);
    }

    [Fact]
    public async Task OutageWithoutEnd_IsGivenUpAfterAWeek()
    {
        _store.Data[1].MalEnabled = false;
        Fail(_anilist.Interjections, times: 100_000);
        Watch(13);
        var until = _clock.Now + SyncQueue.RetryLifetime;
        while (_clock.Now < until)
            await Process(TimeSpan.FromMinutes(10));
        Assert.Equal(1, _queue.PendingCount);

        await Process(SyncQueue.MaxRetryDelay);
        Assert.Equal(0, _queue.PendingCount);
        Assert.StartsWith("failed: ", _recent.Get(1)[0].Result);
    }

    [Fact]
    public void RetryWaits_Double_UpToThreeHours()
        => Assert.Equal([5, 10, 20, 40, 80, 160, 180, 180], Enumerable.Range(1, 8).Select(a => SyncQueue.RetryWait(a).TotalMinutes));

    [Fact]
    public async Task TrackerThatIsDown_IsNotAskedForEveryJob_AndTheOthersAreNotLost()
    {
        Fail(_anilist.Interjections);
        Watch(13);
        Watch(21);
        await Process();
        Assert.Equal(AnilistClient.MaxAttempts, _anilist.Requests.Count);
        Assert.Equal(("completed", 1), OnMal(Second));
        Assert.Equal(("completed", 1), OnMal(Special));

        await Process(SyncQueue.RetryDelay);
        Assert.Equal(("COMPLETED", 1), OnAnilist(Second));
        Assert.Equal(("COMPLETED", 1), OnAnilist(Special));
        Assert.Equal(0, _queue.PendingCount);
    }

    // ---- Restarts -----------------------------------------------------------

    [Fact]
    public async Task JobCutOffByTheStop_IsDoneAfterTheRestart()
    {
        using var stopping = new CancellationTokenSource();
        Watch(11, 12, 13);
        // AniList is done, then Shoko stops while MyAnimeList is being asked.
        _mal.Interjections.Enqueue(() =>
        {
            stopping.Cancel();
            throw new TaskCanceledException();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _queue.ProcessDueAsync(stopping.Token));
        _queue.SaveState();
        var anilistRequests = _anilist.Requests.Count;

        Start();
        Assert.Equal(1, _queue.PendingCount);
        await Process();
        Assert.Equal(("completed", 2), OnMal(First));
        Assert.Equal(("completed", 1), OnMal(Second));
        Assert.Equal(anilistRequests, _anilist.Requests.Count);
    }

    [Fact]
    public async Task ShokoKilledInTheMiddleOfAJob_FindsItInTheFile()
    {
        Watch(13);
        _queue.SaveState();
        // Another watch comes in and is saved while the first is being sent; then the power goes.
        _mal.Interjections.Enqueue(() =>
        {
            Watch(21);
            _queue.SaveState();
            File.Copy(StateFile, StateFile + ".then");
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });
        await Process();

        File.Move(StateFile + ".then", StateFile, overwrite: true);
        Start();
        Assert.Equal(2, _queue.PendingCount);
    }

    [Fact]
    public async Task StateFileOf060_IsLoaded()
    {
        // As 0.6.0 wrote it: a retry for MyAnimeList, a miss, and what was sent; none of the newer fields.
        await File.WriteAllTextAsync(StateFile, """
            {"Version":1,"Plays":{"1:13":{"Watched":true,"PlaybackCount":1}},
             "Jobs":[{"UserID":1,"SeriesID":1,"EpisodeID":13,"Slot":0,"Due":"2026-11-28T12:05:00+00:00","Attempt":2,"Trackers":["mal"],"EventAt":"2026-11-28T12:00:00+00:00","Undo":false,"Repeats":[],"Recheck":false}],
             "Undone":{},"Sent":{"1:anilist:101":{"Status":2,"Progress":1,"At":"2026-11-28T12:00:00+00:00"}},
             "Missed":{"1:mal:1:-1":{"UserID":1,"Tracker":"mal","SeriesID":1,"Slot":-1,"EpisodeID":21,"EventAt":"2026-11-28T11:00:00+00:00","Since":"2026-11-28T11:00:00+00:00","LastChecked":"2026-11-28T11:00:00+00:00"}}}
            """, TestContext.Current.CancellationToken);
        _shoko.Watch(13);
        _shoko.Watch(21);
        _store.Data[1].MalLiveSince = _clock.Now - TimeSpan.FromDays(30);
        Start();
        Assert.Equal(1, _queue.PendingCount);

        await Process(TimeSpan.FromMinutes(5));
        Assert.Equal(("completed", 1), OnMal(Second));
        Assert.Empty(_anilist.Requests);

        await Process(TimeSpan.FromHours(6));
        Assert.Equal(("completed", 1), OnMal(Special));
        Assert.Empty(_anilist.Requests);
    }

    // ---- Rewatches ----------------------------------------------------------

    [Fact]
    public async Task RewatchSavedButNotAnswered_IsCountedOnce()
    {
        _store.Data[1].SyncRewatches = true;
        _store.Data[1].MalEnabled = false;
        Watch(13);
        await Process();
        Assert.Equal(("COMPLETED", 1), OnAnilist(Second));

        // The save goes through, its answer does not come back.
        Watch(13);
        _anilist.Interjections.Enqueue(() => FakeAnilist.Json("""{"data":{"Media":{"id":101,"episodes":1,"status":"FINISHED","mediaListEntry":{"id":1,"status":"COMPLETED","progress":1,"repeat":0,"startedAt":null,"completedAt":null}}}}"""));
        _anilist.Interjections.Enqueue(() =>
        {
            _anilist.Media[Second].Repeat = 1;
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });
        Fail(_anilist.Interjections, times: AnilistClient.MaxAttempts - 1);
        await Process();
        Start();
        await Process(SyncQueue.RetryDelay);
        Assert.Equal(1, _anilist.Media[Second].Repeat);
        Assert.Equal(0, _queue.PendingCount);

        // The next rewatch counts again.
        Watch(13);
        await Process(TimeSpan.FromDays(1));
        Assert.Equal(2, _anilist.Media[Second].Repeat);
    }

    [Fact]
    public async Task RewatchStartedDuringAnOutage_IsNotLostToTheNextEpisode()
    {
        _store.Data[1].SyncRewatches = true;
        _store.Data[1].MalEnabled = false;
        Watch(11, 12);
        await Process();
        _anilist.Media[First].Episodes = 24;

        Fail(_anilist.Interjections);
        Watch(11);
        await Process();
        Watch(12);
        await Process();
        Assert.Equal(("REPEATING", 2), OnAnilist(First));
    }

    [Theory]
    [InlineData(11)]
    [InlineData(11, 12)]
    public async Task RewatchTheUserEnteredByHandDuringAnOutage_IsNotCountedTwice(params int[] episodes)
    {
        _store.Data[1].SyncRewatches = true;
        Watch(11, 12);
        await Process();
        _clock.Now += TimeSpan.FromDays(3);
        Fail(_anilist.Interjections, HttpStatusCode.Forbidden, 1000);
        Fail(_mal.Interjections, HttpStatusCode.Forbidden, 1000);
        Watch(episodes);
        await Process();
        Assert.Equal(1, _queue.PendingCount);

        // The sites refuse the server only; the user raises the count in the browser.
        _clock.Now += TimeSpan.FromHours(1);
        (_anilist.Media[First].Repeat, _anilist.Media[First].UpdatedAt) = (1, _clock.Now);
        (_mal.Media[Mal + First].Times, _mal.Media[Mal + First].UpdatedAt) = (1, _clock.Now);
        _anilist.Interjections.Clear();
        _mal.Interjections.Clear();
        await Process(SyncQueue.MaxRetryDelay);

        Assert.Equal(0, _queue.PendingCount);
        Assert.Equal(("COMPLETED", 2), OnAnilist(First));
        Assert.Equal(("completed", 2), OnMal(First));
        Assert.Equal((1, 1), (_anilist.Media[First].Repeat, _mal.Media[Mal + First].Times));
        Assert.False(_mal.Media[Mal + First].Rewatching);

        // A rewatch after that counts.
        Watch(11, 12);
        await Process(TimeSpan.FromDays(1));
        Assert.Equal((2, 2), (_anilist.Media[First].Repeat, _mal.Media[Mal + First].Times));
    }

    [Fact]
    public async Task RewatchWhoseAnswerGotLost_IsNotCountedAgain_WhenTheFirstEpisodeIsPlayedOnceMore()
    {
        _store.Data[1].SyncRewatches = true;
        _store.Data[1].MalEnabled = false;
        Watch(11, 12);
        await Process();
        _clock.Now += TimeSpan.FromDays(3);

        // The save goes through every time, its answer never comes.
        _anilist.LostAnswers = AnilistClient.MaxAttempts;
        Watch(11, 12);
        await Process();
        Assert.Equal((1, 1), (_anilist.Media[First].Repeat, _queue.PendingCount));

        // Episode 1 is played once more before the next try: a new rewatch has begun, and the last one is not finished again.
        Watch(11);
        await Process(SyncQueue.RetryDelay);
        Assert.Equal(("REPEATING", 1), OnAnilist(First));
        Assert.Equal(1, _anilist.Media[First].Repeat);
    }

    [Fact]
    public async Task RewatchSentJustBeforeAPowerCut_IsNotCountedAgain()
    {
        _store.Data[1].SyncRewatches = true;
        _store.Data[1].MalEnabled = false;
        Watch(11, 12);
        await Process();
        _clock.Now += TimeSpan.FromDays(3);
        Watch(11, 12);
        _queue.SaveState();
        var before = File.ReadAllBytes(StateFile);
        await Process();
        Assert.Equal(1, _anilist.Media[First].Repeat);

        // The power went before the file was written again.
        File.WriteAllBytes(StateFile, before);
        Start();
        Assert.Equal(1, _queue.PendingCount);
        await Process(SyncQueue.RetryDelay);
        Assert.Equal(1, _anilist.Media[First].Repeat);
        Assert.Equal(0, _queue.PendingCount);
    }

    [Fact]
    public async Task NewSeasonTheFileDoesNotHave_IsNotMarkedFinished_AndIsSentOnceTheFileHasIt()
    {
        const int NewSeason = 200;
        // A season of two, finished airing; its first episode is AniDB's third.
        _anilist.Media[NewSeason] = new() { Episodes = 2 };
        _mal.Media[Mal + NewSeason] = new() { Episodes = 2 };
        _mappings.For(TrackerIDs.Anilist)[10] = [new(First, 1, 2, 1)];
        _mappings.For(TrackerIDs.MyAnimeList)[10] = [new(Mal + First, 1, 2, 1)];
        _shoko.Links.Add(AdapterTests.Link("anilist", $"{NewSeason}", ordering: 0, crossSources: [("mal", $"{Mal + NewSeason}")]));
        _shoko.Watch(11);
        _shoko.Watch(12);

        Watch(13);
        await Process();
        Assert.Equal((null, 0), OnAnilist(NewSeason));
        Assert.Equal((null, 0), OnMal(NewSeason));

        _mappings.For(TrackerIDs.Anilist)[10] = [new(First, 1, 2, 1), new(NewSeason, 3, null, 1)];
        _mappings.For(TrackerIDs.MyAnimeList)[10] = [new(Mal + First, 1, 2, 1), new(Mal + NewSeason, 3, null, 1)];
        await Process(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));
        Assert.Equal(("CURRENT", 1), OnAnilist(NewSeason));
        Assert.Equal(("watching", 1), OnMal(NewSeason));
    }
}
