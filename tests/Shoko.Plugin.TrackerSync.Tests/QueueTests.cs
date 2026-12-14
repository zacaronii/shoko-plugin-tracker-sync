// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.TrackerSync.Tests;

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// A tiny Shoko: one user, one series (AniDB 10) with regular episodes 1-3 and
/// special S1, and their watch state.
/// </summary>
internal sealed class FakeShoko
{
    public const int SeriesID = 1;

    public Mock<IUser> User { get; } = new();

    public Mock<IShokoSeries> Series { get; } = new();

    public Dictionary<int, Mock<IShokoEpisode>> Episodes { get; } = [];

    public Dictionary<int, (DateTime? LastPlayedAt, int PlaybackCount)> Watched { get; } = [];

    public Mock<IUserDataService> UserData { get; } = new();

    public Mock<IUserService> Users { get; } = new();

    public Mock<IMetadataService> Metadata { get; } = new();

    public List<IMetadataSeriesCrossReference> Links { get; } = [];

    public FakeShoko()
    {
        User.Setup(u => u.LocalID).Returns(1);
        User.Setup(u => u.Username).Returns("Viewer");
        Users.Setup(u => u.GetUserByID(1)).Returns(User.Object);

        AddEpisode(11, EpisodeType.Episode, 1);
        AddEpisode(12, EpisodeType.Episode, 2);
        AddEpisode(13, EpisodeType.Episode, 3);
        AddEpisode(21, EpisodeType.Special, 1);
        AddEpisode(31, EpisodeType.Credits, 1);

        Series.Setup(s => s.Title).Returns("Test Anime");
        Series.Setup(s => s.AnidbAnimeID).Returns(10);
        Series.Setup(s => s.Episodes).Returns(() => [.. Episodes.Values.Select(e => e.Object)]);
        Series.Setup(s => s.MetadataSeriesCrossReferences).Returns(() => Links);
        Series.Setup(s => s.MetadataMovieCrossReferences).Returns([]);
        Metadata.Setup(m => m.GetShokoSeriesByID(SeriesID)).Returns(Series.Object);

        UserData.Setup(u => u.GetEpisodeUserData(It.IsAny<IShokoEpisode>(), It.IsAny<IUser>()))
            .Returns((IShokoEpisode episode, IUser _) => Data(episode.LocalID));
    }

    private void AddEpisode(int id, EpisodeType type, int number)
    {
        var episode = new Mock<IShokoEpisode>();
        episode.Setup(e => e.LocalID).Returns(id);
        episode.Setup(e => e.ShokoSeriesID).Returns(SeriesID);
        episode.Setup(e => e.Type).Returns(type);
        episode.Setup(e => e.EpisodeNumber).Returns(number);
        Episodes[id] = episode;
        Metadata.Setup(m => m.GetShokoEpisodeByID(id)).Returns(episode.Object);
    }

    public IEpisodeUserData Data(int episodeID)
    {
        var (last, count) = Watched.GetValueOrDefault(episodeID);
        var data = new Mock<IEpisodeUserData>();
        data.Setup(d => d.LastPlayedAt).Returns(last);
        data.Setup(d => d.PlaybackCount).Returns(count);
        return data.Object;
    }

    /// <summary>When set, a watch is played at its time (as Shoko stores it: local time), else at a fixed date.</summary>
    public ManualClock? Clock { get; set; }

    public void Watch(int episodeID)
    {
        var (_, count) = Watched.GetValueOrDefault(episodeID);
        Watched[episodeID] = (Clock?.Now.LocalDateTime ?? new DateTime(2026, 11, 28), count + 1);
    }

    /// <summary>Unwatches as Shoko does: the last played time goes, the play count stays.</summary>
    public void Unwatch(int episodeID)
    {
        var (_, count) = Watched.GetValueOrDefault(episodeID);
        Watched[episodeID] = (null, count);
    }

    public EpisodeUserDataSavedEventArgs Saved(int episodeID, EpisodeUserDataSaveReason reason = EpisodeUserDataSaveReason.LastPlayedAt | EpisodeUserDataSaveReason.PlaybackCount, string? importSource = null)
        => new()
        {
            VideoReason = VideoUserDataSaveReason.PlaybackEnd,
            Reason = reason,
            ImportSource = importSource,
            User = User.Object,
            Episode = Episodes[episodeID].Object,
            UserData = Data(episodeID),
        };
}

public class EventFilterTests
{
    [Fact]
    public void Watch_IsAWatchEvent()
    {
        var shoko = new FakeShoko();
        shoko.Watch(11);
        Assert.True(ShokoAdapter.IsWatchEvent(shoko.Saved(11)));
    }

    [Fact]
    public void Credits_AreIgnored()
    {
        var shoko = new FakeShoko();
        shoko.Watch(31);
        Assert.False(ShokoAdapter.IsWatchEvent(shoko.Saved(31)));
    }

    [Fact]
    public void Special_IsAWatchEvent_ForTheSpecialsScope()
    {
        // Specials count only where the mapping file maps AniDB specials (anidb:N:S) to an entry of their own.
        var shoko = new FakeShoko();
        shoko.Watch(21);
        Assert.True(ShokoAdapter.IsWatchEvent(shoko.Saved(21)));
        Assert.Equal(EpisodeScope.Special, ShokoAdapter.ScopeOf(shoko.Episodes[21].Object));
    }

    [Fact]
    public void Unwatch_IsNotAWatch_ButAnUnwatch()
    {
        var shoko = new FakeShoko();
        Assert.False(ShokoAdapter.IsWatchEvent(shoko.Saved(11, EpisodeUserDataSaveReason.LastPlayedAt)));

        // Shoko's unwatch keeps the play count: that is still an unwatch.
        shoko.Watch(11);
        shoko.Unwatch(11);
        var e = shoko.Saved(11, EpisodeUserDataSaveReason.LastPlayedAt);
        Assert.Equal(1, e.UserData.PlaybackCount);
        Assert.False(ShokoAdapter.IsWatchEvent(e));
        Assert.True(ShokoAdapter.IsUnwatchEvent(e));
    }

    [Fact]
    public void Watch_IsNotAnUnwatch()
    {
        var shoko = new FakeShoko();
        shoko.Watch(11);
        Assert.False(ShokoAdapter.IsUnwatchEvent(shoko.Saved(11)));
        shoko.Watch(31);
        shoko.Unwatch(31);
        Assert.False(ShokoAdapter.IsUnwatchEvent(shoko.Saved(31, EpisodeUserDataSaveReason.LastPlayedAt)));
    }

    [Fact]
    public void Import_IsIgnored()
    {
        var shoko = new FakeShoko();
        shoko.Watch(11);
        Assert.False(ShokoAdapter.IsWatchEvent(shoko.Saved(11, EpisodeUserDataSaveReason.Import | EpisodeUserDataSaveReason.LastPlayedAt, "anidb")));
    }

    [Fact]
    public void FavoriteOrRating_IsIgnored()
    {
        var shoko = new FakeShoko();
        shoko.Watch(11);
        Assert.False(ShokoAdapter.IsWatchEvent(shoko.Saved(11, EpisodeUserDataSaveReason.IsFavorite)));
        Assert.False(ShokoAdapter.IsWatchEvent(shoko.Saved(11, EpisodeUserDataSaveReason.UserRating)));
    }
}

public class AdapterTests
{
    [Fact]
    public void Snapshot_CountsRegularEpisodesOnly()
    {
        var shoko = new FakeShoko();
        shoko.Watch(11);
        shoko.Watch(13);
        shoko.Watch(21);

        var snapshot = ShokoAdapter.BuildSnapshot(shoko.Series.Object, shoko.Episodes[13].Object, shoko.User.Object, shoko.UserData.Object);

        Assert.Equal([1, 3], snapshot.Watched.Keys.Order());
        Assert.Equal(EpisodeScope.Regular, snapshot.Scope);
        Assert.Equal(3, snapshot.TriggerEpisodeNumber);
        Assert.Equal(10, snapshot.AnidbAnimeID);
        Assert.False(snapshot.TriggerIsRepeat);
    }

    [Fact]
    public void Snapshot_UnwatchedEpisodeWithAPlayCount_IsNotWatched()
    {
        var shoko = new FakeShoko();
        shoko.Watch(11);
        shoko.Watch(12);
        shoko.Unwatch(11);

        var snapshot = ShokoAdapter.BuildSnapshot(shoko.Series.Object, shoko.Episodes[12].Object, shoko.User.Object, shoko.UserData.Object);
        Assert.Equal([2], snapshot.Watched.Keys);
    }

    [Fact]
    public void Snapshot_RepeatWatch_ComesFromTheObservedRewatches_NotThePlayCount()
    {
        var shoko = new FakeShoko();
        shoko.Watch(11);
        shoko.Watch(11);
        Assert.False(ShokoAdapter.BuildSnapshot(shoko.Series.Object, shoko.Episodes[11].Object, shoko.User.Object, shoko.UserData.Object).TriggerIsRepeat);
        var snapshot = ShokoAdapter.BuildSnapshot(shoko.Series.Object, shoko.Episodes[11].Object, shoko.User.Object, shoko.UserData.Object, new HashSet<int> { 11 });
        Assert.True(snapshot.TriggerIsRepeat);
        Assert.Equal([1], snapshot.Rewatched);
    }

    [Fact]
    public void ShokoAnilistLinks_AreRead()
    {
        var shoko = new FakeShoko();
        shoko.Links.Add(Link("anilist", "555", ordering: 1));
        shoko.Links.Add(Link("tmdb", "42", ordering: 0));
        shoko.Links.Add(Link("anilist", "444", ordering: 0));

        Assert.Equal([444, 555], ShokoAdapter.GetLinkedAnilistIDs(shoko.Series.Object));
    }

    [Fact]
    public void MalIDs_AreReadFromShokosAnilistEntries()
    {
        var shoko = new FakeShoko();
        shoko.Links.Add(Link("anilist", "555", ordering: 1, crossSources: [("mal", "58518"), ("anidb", "18563")]));
        shoko.Links.Add(Link("tmdb", "42", ordering: 0, crossSources: [("mal", "9999")]));
        shoko.Links.Add(Link("anilist", "444", ordering: 0, crossSources: [("mal", "52482")]));
        shoko.Links.Add(Link("anilist", "666", ordering: 2));

        Assert.Equal([52482, 58518], ShokoAdapter.GetLinkedMalIDs(shoko.Series.Object));

        shoko.Watch(11);
        var snapshot = ShokoAdapter.BuildSnapshot(shoko.Series.Object, shoko.Episodes[11].Object, shoko.User.Object, shoko.UserData.Object);
        Assert.Equal([52482, 58518], snapshot.LinkedMalIDs);
    }

    [Fact]
    public void MalIDs_AreEmpty_WithoutAnilistData()
    {
        var shoko = new FakeShoko();
        shoko.Links.Add(Link("anilist", "555", ordering: 0));
        Assert.Empty(ShokoAdapter.GetLinkedMalIDs(shoko.Series.Object));
    }

    [Fact]
    public void OwnUserConfiguration_WinsOverTheAccountsList()
    {
        var config = new TrackerSyncConfiguration { Accounts = [new() { ShokoUsername = "viewer", AccessToken = "from-list", Enabled = true }] };
        Assert.Equal("own", ShokoAdapter.ResolveSettings("Viewer", Make.Settings(token: "own"), config)?.AccessToken);
        Assert.Equal("from-list", ShokoAdapter.ResolveSettings("Viewer", Make.Settings(token: null), config)?.AccessToken);
        Assert.Equal("from-list", ShokoAdapter.ResolveSettings("Viewer", null, config)?.AccessToken);
        Assert.Null(ShokoAdapter.ResolveSettings("Someone", null, config));
    }

    internal static IMetadataSeriesCrossReference Link(string source, string id, int ordering, (string Source, string ID)[]? crossSources = null)
    {
        var link = new Mock<IMetadataSeriesCrossReference>();
        var parsed = MetadataSource.Parse(source);
        link.Setup(l => l.Source).Returns(parsed);
        link.Setup(l => l.ProviderID).Returns(new MetadataGuid(parsed, MetadataEntityType.Series, id));
        link.Setup(l => l.Ordering).Returns(ordering);
        if (crossSources is not null)
        {
            // The linked entry as Shoko stores it, with the IDs other sources gave it.
            var entry = new Mock<ISeries>();
            entry.Setup(e => e.CrossSourceIDs).Returns([.. crossSources.Select(c => new MetadataGuid(MetadataSource.Parse(c.Source), MetadataEntityType.Series, c.ID))]);
            link.As<IMetadataCrossReference>().Setup(l => l.Provider).Returns(entry.Object);
        }
        return link.Object;
    }
}

public class RewatchDetectionTests
{
    private static readonly PluginStateStore State = PluginStateStore.InMemory(NullLogger.Instance);

    [Fact]
    public void MarkUnmarkMark_IsNotARewatch()
    {
        var state = PluginStateStore.InMemory(NullLogger.Instance);
        Assert.False(state.ObservePlay(1, 11, watched: true, playbackCount: 1));
        Assert.False(state.ObservePlay(1, 11, watched: false, playbackCount: 1));
        // Shoko's unwatch kept the count; marking again raises it to 2.
        Assert.False(state.ObservePlay(1, 11, watched: true, playbackCount: 2));
    }

    [Fact]
    public void WatchedThenPlayedAgain_IsARewatch()
    {
        var state = PluginStateStore.InMemory(NullLogger.Instance);
        Assert.False(state.ObservePlay(1, 11, watched: true, playbackCount: 1));
        Assert.True(state.ObservePlay(1, 11, watched: true, playbackCount: 2));
        // The same play reported again is not another one.
        Assert.False(state.ObservePlay(1, 11, watched: true, playbackCount: 2));
        // Per user.
        Assert.False(State.ObservePlay(2, 11, watched: true, playbackCount: 5));
    }

    [Fact]
    public void NeverSeenBefore_IsNotARewatch_ButASeededEpisodeCanBe()
    {
        var state = PluginStateStore.InMemory(NullLogger.Instance);
        Assert.False(state.ObservePlay(1, 11, watched: true, playbackCount: 3));
        state.SeedPlay(1, 12, watched: true, playbackCount: 1);
        Assert.True(state.ObservePlay(1, 12, watched: true, playbackCount: 2));
        state.SeedPlay(1, 13, watched: false, playbackCount: 1);
        Assert.False(state.ObservePlay(1, 13, watched: true, playbackCount: 2));
    }

    [Fact]
    public void State_SurvivesARestart()
    {
        var folder = Directory.CreateTempSubdirectory("tracker-sync-test");
        try
        {
            var file = Path.Combine(folder.FullName, "state.json");
            var first = new PluginStateStore(file, NullLogger.Instance);
            first.ObservePlay(1, 11, watched: true, playbackCount: 1);
            first.Flush();
            Assert.Single(Directory.GetFiles(folder.FullName));

            var again = new PluginStateStore(file, NullLogger.Instance);
            Assert.True(again.ObservePlay(1, 11, watched: true, playbackCount: 2));

            // A broken file starts empty instead of failing.
            File.WriteAllText(file, "{ not json");
            Assert.False(new PluginStateStore(file, NullLogger.Instance).ObservePlay(1, 11, watched: true, playbackCount: 3));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void DamagedStateFile_IsKeptUnderAnotherName()
    {
        var folder = Directory.CreateTempSubdirectory("tracker-sync-test");
        try
        {
            var file = Path.Combine(folder.FullName, "state.json");
            File.WriteAllText(file, "{ \"Jobs\": [ half a fi");
            var log = new ListLogger();
            var state = new PluginStateStore(file, log);
            state.ObservePlay(1, 11, watched: true, playbackCount: 1);
            state.Flush();

            var aside = Assert.Single(Directory.GetFiles(folder.FullName), f => f != file);
            Assert.Equal("{ \"Jobs\": [ half a fi", File.ReadAllText(aside));
            Assert.Contains(log.Lines, l => l.StartsWith("Warning") && l.Contains(aside));
            Assert.True(new PluginStateStore(file, NullLogger.Instance).ObservePlay(1, 11, watched: true, playbackCount: 2));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StateFileThatCannotBeOpened_IsTriedAgain_AndNeverWrittenOver(bool freeAgain)
    {
        var folder = Directory.CreateTempSubdirectory("tracker-sync-test");
        try
        {
            var file = Path.Combine(folder.FullName, "state.json");
            var first = new PluginStateStore(file, NullLogger.Instance);
            first.ObservePlay(1, 11, watched: true, playbackCount: 1);
            first.Flush();
            var before = File.ReadAllText(file);

            // A backup holds the file: for a moment, or the whole time.
            PluginStateStore state;
            using (var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                state = new PluginStateStore(file, NullLogger.Instance, _ => { if (freeAgain) held.Dispose(); });
            Assert.Equal(freeAgain, state.ObservePlay(1, 11, watched: true, playbackCount: 2));
            state.Flush();

            var others = Directory.GetFiles(folder.FullName).Where(f => f != file).ToList();
            if (freeAgain)
                Assert.Empty(others);
            else
                Assert.Equal(before, File.ReadAllText(Assert.Single(others)));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}

public class QueueTests
{
    private static (SyncQueue Queue, FakeAnilist Anilist, ManualClock Clock, FakeShoko Shoko) Setup(TrackerSyncUserConfiguration? own, TrackerSyncConfiguration? config = null)
    {
        config ??= new TrackerSyncConfiguration { DebounceSeconds = 15 };
        var shoko = new FakeShoko();
        var (client, anilist) = Make.Client();
        anilist.Media[100] = new() { Episodes = 3 };
        var mappings = new FakeMappings(new() { [10] = [MappingTarget.Identity(100)] });
        var sync = Make.Sync(client, mappings, config);
        var clock = new ManualClock();
        shoko.Clock = clock;
        var queue = new SyncQueue(shoko.UserData.Object, shoko.Users.Object, shoko.Metadata.Object, _ => own, () => config, sync, clock, NullLogger.Instance);
        return (queue, anilist, clock, shoko);
    }

    [Fact]
    public async Task EventsForOneSeries_AreGatheredIntoOneUpdate()
    {
        var (queue, anilist, clock, shoko) = Setup(Make.Settings());
        foreach (var id in new[] { 11, 12 })
        {
            shoko.Watch(id);
            queue.OnEpisodeUserDataSaved(null, shoko.Saved(id));
        }

        Assert.Equal(1, queue.PendingCount);
        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);
        Assert.Empty(anilist.Requests);

        clock.Now += TimeSpan.FromSeconds(16);
        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);

        Assert.Single(anilist.Mutations);
        Assert.Equal(2, anilist.Media[100].Progress);
        Assert.Equal("CURRENT", anilist.Media[100].Status);
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public void NoToken_NothingIsQueued()
    {
        var (queue, _, _, shoko) = Setup(Make.Settings(token: null));
        shoko.Watch(11);
        queue.OnEpisodeUserDataSaved(null, shoko.Saved(11));
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public async Task SpecialWatched_WithoutASpecialsMapping_SendsNothing()
    {
        var (queue, anilist, clock, shoko) = Setup(Make.Settings());
        shoko.Watch(21);
        queue.OnEpisodeUserDataSaved(null, shoko.Saved(21));
        clock.Now += TimeSpan.FromSeconds(16);
        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);
        Assert.Empty(anilist.Mutations);
        Assert.Equal(0, anilist.Media[100].Progress);
    }

    [Fact]
    public void CreditsWatched_NothingIsQueued()
    {
        var (queue, _, _, shoko) = Setup(Make.Settings());
        shoko.Watch(31);
        queue.OnEpisodeUserDataSaved(null, shoko.Saved(31));
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public async Task TransientFailure_IsTriedAgainLater()
    {
        var (queue, anilist, clock, shoko) = Setup(Make.Settings(), new TrackerSyncConfiguration { DebounceSeconds = 0 });
        for (var i = 0; i < AnilistClient.MaxAttempts; i++)
            anilist.Interjections.Enqueue(() => new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway));
        shoko.Watch(11);
        queue.OnEpisodeUserDataSaved(null, shoko.Saved(11));

        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, queue.PendingCount);
        Assert.Equal(0, anilist.Media[100].Progress);

        clock.Now += SyncQueue.RetryDelay;
        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, queue.PendingCount);
        Assert.Equal(1, anilist.Media[100].Progress);
    }

    [Fact]
    public async Task PendingAndRetryingJobs_SurviveARestart()
    {
        var folder = Directory.CreateTempSubdirectory("tracker-sync-test");
        try
        {
            var file = Path.Combine(folder.FullName, "state.json");
            var config = new TrackerSyncConfiguration { DebounceSeconds = 15 };
            var shoko = new FakeShoko();
            var (client, anilist) = Make.Client();
            anilist.Media[100] = new() { Episodes = 3 };
            var mappings = new FakeMappings(new() { [10] = [MappingTarget.Identity(100)] });
            var clock = new ManualClock();
            shoko.Clock = clock;
            var own = Make.Settings();

            // A watch still gathering when Shoko stops.
            var first = new SyncQueue(shoko.UserData.Object, shoko.Users.Object, shoko.Metadata.Object, () => config, [SyncQueue.AnilistLane(Make.Sync(client, mappings, config), new MemorySettings(own), () => config, NullLogger.Instance)], clock, NullLogger.Instance, new PluginStateStore(file, NullLogger.Instance));
            shoko.Watch(11);
            first.OnEpisodeUserDataSaved(null, shoko.Saved(11));
            first.SaveState();

            var second = new SyncQueue(shoko.UserData.Object, shoko.Users.Object, shoko.Metadata.Object, () => config, [SyncQueue.AnilistLane(Make.Sync(client, mappings, config), new MemorySettings(own), () => config, NullLogger.Instance)], clock, NullLogger.Instance, new PluginStateStore(file, NullLogger.Instance));
            Assert.Equal(1, second.PendingCount);

            // It fails for a passing reason; the retry is saved too.
            for (var i = 0; i < AnilistClient.MaxAttempts; i++)
                anilist.Interjections.Enqueue(() => new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway));
            clock.Now += TimeSpan.FromSeconds(16);
            await second.ProcessDueAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, anilist.Media[100].Progress);

            var third = new SyncQueue(shoko.UserData.Object, shoko.Users.Object, shoko.Metadata.Object, () => config, [SyncQueue.AnilistLane(Make.Sync(client, mappings, config), new MemorySettings(own), () => config, NullLogger.Instance)], clock, NullLogger.Instance, new PluginStateStore(file, NullLogger.Instance));
            Assert.Equal(1, third.PendingCount);
            clock.Now += SyncQueue.RetryDelay;
            await third.ProcessDueAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1, anilist.Media[100].Progress);
            Assert.Equal(0, third.PendingCount);
            Assert.Equal(0, new SyncQueue(shoko.UserData.Object, shoko.Users.Object, shoko.Metadata.Object, () => config, [], clock, NullLogger.Instance, new PluginStateStore(file, NullLogger.Instance)).PendingCount);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private sealed class MemorySettings(TrackerSyncUserConfiguration own) : IUserSettingsStore
    {
        public TrackerSyncUserConfiguration Load(IUser user) => own;

        public void Update(IUser user, Action<TrackerSyncUserConfiguration> change) => change(own);
    }

    [Fact]
    public async Task MappingsNotLoaded_IsRetried_NotDropped()
    {
        var config = new TrackerSyncConfiguration { DebounceSeconds = 0 };
        var shoko = new FakeShoko();
        var (client, anilist) = Make.Client();
        anilist.Media[100] = new() { Episodes = 3 };
        var mappings = new FlakyMappings(failures: 1, [MappingTarget.Identity(100)]);
        var clock = new ManualClock();
        shoko.Clock = clock;
        var own = Make.Settings();
        var queue = new SyncQueue(shoko.UserData.Object, shoko.Users.Object, shoko.Metadata.Object, _ => own, () => config, Make.Sync(client, mappings, config), clock, NullLogger.Instance);
        shoko.Watch(11);
        queue.OnEpisodeUserDataSaved(null, shoko.Saved(11));

        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, queue.PendingCount);
        Assert.Equal(0, anilist.Media[100].Progress);

        clock.Now += SyncQueue.RetryDelay;
        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, anilist.Media[100].Progress);
    }

    private sealed class FlakyMappings(int failures, IReadOnlyList<MappingTarget> targets) : IMappingSource
    {
        private int _failures = failures;

        public Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, CancellationToken cancellationToken)
            => _failures-- > 0 ? throw new MappingsUnavailableException("not loaded") : Task.FromResult(targets);
    }

    [Fact]
    public async Task BrokenShoko_NeverThrows()
    {
        var (queue, _, _, shoko) = Setup(Make.Settings(), new TrackerSyncConfiguration { DebounceSeconds = 0 });
        shoko.Watch(11);
        queue.OnEpisodeUserDataSaved(null, shoko.Saved(11));
        shoko.Metadata.Setup(m => m.GetShokoSeriesByID(It.IsAny<int>())).Throws(new InvalidOperationException("boom"));

        await queue.ProcessDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, queue.PendingCount);

        // A broken event is swallowed too.
        queue.OnEpisodeUserDataSaved(null, null!);
    }
}

public class MissedStateTests
{
    [Fact]
    public void Misses_SurviveARestart_AndComeDueEverySixHours()
    {
        var file = Path.Combine(Path.GetTempPath(), $"tracker-sync-missed-{Guid.NewGuid():N}.json");
        try
        {
            var start = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
            var first = new PluginStateStore(file, NullLogger.Instance);
            first.RecordMissed(1, TrackerIDs.MyAnimeList, 7, 0, 71, start - TimeSpan.FromMinutes(1), start);
            first.Flush();

            var reopened = new PluginStateStore(file, NullLogger.Instance);
            Assert.Equal(1, reopened.MissedCount);
            Assert.Empty(reopened.TakeDueMissed(start + TimeSpan.FromHours(5)));

            var due = Assert.Single(reopened.TakeDueMissed(start + TimeSpan.FromHours(6)));
            Assert.Equal((1, TrackerIDs.MyAnimeList, 7, 0, 71), (due.UserID, due.Tracker, due.SeriesID, due.Slot, due.EpisodeID));
            Assert.Equal(start - TimeSpan.FromMinutes(1), due.EventAt);
            // Taken: not due again until six more hours.
            Assert.Empty(reopened.TakeDueMissed(start + TimeSpan.FromHours(7)));

            reopened.ClearMissed(1, TrackerIDs.MyAnimeList, 7, 0);
            Assert.Equal(0, reopened.MissedCount);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
