// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.TrackerSync.Tests;

/// <summary>
/// The central never-lower check: direct, and end to end through both
/// trackers with a planner that tries to lower everything.
/// </summary>
public class GuardTests
{
    private static readonly FuzzyDate Day1 = new(2025, 1, 2);
    private static readonly FuzzyDate Day2 = new(2026, 3, 4);

    private static TrackerMedia Media(ListStatus? status, int progress, int repeat = 0, bool dates = false, int? episodes = 12, bool airing = false)
        => new(7, episodes, new TrackerEntry(status, progress, repeat, dates ? Day1 : FuzzyDate.None, dates ? Day1 : FuzzyDate.None), airing);

    [Fact]
    public void LowerProgress_IsTakenOut()
        => Assert.Null(EntryGuard.Apply(Media(ListStatus.Current, 8), new EntryUpdate(7, Progress: 3)));

    [Fact]
    public void LowerRepeat_IsTakenOut()
        => Assert.Null(EntryGuard.Apply(Media(ListStatus.Completed, 12, repeat: 3), new EntryUpdate(7, Repeat: 1)));

    [Theory]
    [InlineData(ListStatus.Completed, ListStatus.Current)]
    [InlineData(ListStatus.Completed, ListStatus.Planning)]
    [InlineData(ListStatus.Current, ListStatus.Planning)]
    [InlineData(ListStatus.Repeating, ListStatus.Current)]
    [InlineData(ListStatus.Current, ListStatus.Paused)]
    [InlineData(ListStatus.Current, ListStatus.Dropped)]
    [InlineData(ListStatus.Current, ListStatus.Repeating)]
    public void BackwardStatus_IsTakenOut(ListStatus from, ListStatus to)
        => Assert.Null(EntryGuard.Apply(Media(from, 5), new EntryUpdate(7, Status: to)));

    [Fact]
    public void ExistingDates_AreNeverReplacedOrCleared()
    {
        Assert.Null(EntryGuard.Apply(Media(ListStatus.Current, 5, dates: true), new EntryUpdate(7, StartedAt: Day2, CompletedAt: Day2)));
        Assert.Null(EntryGuard.Apply(Media(ListStatus.Current, 5, dates: true), new EntryUpdate(7, StartedAt: FuzzyDate.None, CompletedAt: FuzzyDate.None)));
        Assert.Equal(Day2, EntryGuard.Apply(Media(ListStatus.Current, 5), new EntryUpdate(7, StartedAt: Day2))!.StartedAt);
    }

    [Fact]
    public void Completed_WhileAiring_IsTakenOut()
    {
        var update = EntryGuard.Apply(Media(ListStatus.Current, 11, airing: true), new EntryUpdate(7, Status: ListStatus.Completed, Progress: 12));
        Assert.Null(update!.Status);
        Assert.Equal(12, update.Progress);
    }

    [Fact]
    public void NewEntry_CompletedWhileAiring_IsAddedAsWatching_WithoutACompletionDate()
    {
        var airing = new TrackerMedia(7, 12, null, Airing: true);
        var update = EntryGuard.Apply(airing, new EntryUpdate(7, Status: ListStatus.Completed, Progress: 12, StartedAt: Day1, CompletedAt: Day2));
        Assert.Equal((ListStatus.Current, 12, Day1), (update!.Status, update.Progress, update.StartedAt));
        Assert.Null(update.CompletedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ListStatus.Planning)]
    [InlineData(ListStatus.Paused)]
    [InlineData(ListStatus.Repeating)]
    public void NewEntry_NeverGoesOutWithoutAStatus(ListStatus? status)
        => Assert.Null(EntryGuard.Apply(new TrackerMedia(7, 12, null), new EntryUpdate(7, Status: status, Progress: 3, StartedAt: Day1)));

    private static EntryUpdate? CompletesNew(TrackerMedia media, MappingTarget target, SeriesSnapshot snapshot, PlanOptions options)
        => new(media.ID, Status: ListStatus.Completed, Progress: 3, CompletedAt: Day2);

    private static EntryUpdate? NoStatus(TrackerMedia media, MappingTarget target, SeriesSnapshot snapshot, PlanOptions options)
        => new(media.ID, Progress: 3);

    [Fact]
    public async Task Anilist_NewAiringEntry_PlannedCompleted_IsAddedAsCurrent_AndNeverWithoutAStatus()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 3, MediaStatus = "RELEASING" };
        var mappings = new FakeMappings(new() { [10] = [MappingTarget.Identity(100)] });
        var account = new TrackerAccount(FakeAnilist.Token, false, false);
        var sync = new SyncService(client, mappings, () => new TrackerSyncConfiguration(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { Planner = CompletesNew };

        Assert.Equal([SyncOutcome.Sent], await sync.SyncAccountAsync(account, "user", Make.Snapshot(10, [1, 2, 3], 3), TestContext.Current.CancellationToken));
        var variables = Assert.Single(fake.Mutations)["variables"]!.AsObject();
        Assert.Equal("CURRENT", variables["status"]!.GetValue<string>());
        Assert.False(variables.ContainsKey("completedAt"));

        fake.Media[200] = new() { Episodes = 3 };
        var none = new SyncService(client, new FakeMappings(new() { [20] = [MappingTarget.Identity(200)] }), () => new TrackerSyncConfiguration(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { Planner = NoStatus };
        Assert.Equal([SyncOutcome.UpToDate], await none.SyncAccountAsync(account, "user", Make.Snapshot(20, [1, 2, 3], 3), TestContext.Current.CancellationToken));
        Assert.Single(fake.Mutations);
    }

    [Fact]
    public async Task Mal_NewAiringEntry_PlannedCompleted_IsAddedAsWatching_AndNeverWithoutAStatus()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 3, AiringStatus = "currently_airing" };
        var mappings = new ProviderMappings(new() { [TrackerIDs.MyAnimeList] = new() { [10] = [MappingTarget.Identity(5100)], [20] = [MappingTarget.Identity(5200)] } });
        var account = new TrackerAccount(FakeMal.Token, false, false);
        var sync = new SyncService(client, mappings, () => new TrackerSyncConfiguration(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { Planner = CompletesNew };

        Assert.Equal([SyncOutcome.Sent], await sync.SyncAccountAsync(account, "user", Make.Snapshot(10, [1, 2, 3], 3), TestContext.Current.CancellationToken));
        var patch = Assert.Single(fake.Patches);
        Assert.Equal("watching", patch.Form["status"]);
        Assert.False(patch.Form.ContainsKey("finish_date"));
        Assert.Equal(("watching", 3), (fake.Media[5100].Status, fake.Media[5100].Watched));

        fake.Media[5200] = new() { Episodes = 3 };
        var none = new SyncService(client, mappings, () => new TrackerSyncConfiguration(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { Planner = NoStatus };
        Assert.Equal([SyncOutcome.UpToDate], await none.SyncAccountAsync(account, "user", Make.Snapshot(20, [1, 2, 3], 3), TestContext.Current.CancellationToken));
        Assert.Single(fake.Patches);
    }

    [Fact]
    public void Progress_IsClampedToTheCount()
        => Assert.Equal(12, EntryGuard.Apply(Media(ListStatus.Current, 5), new EntryUpdate(7, Progress: 40))!.Progress);

    [Fact]
    public void RewatchStart_MayStartProgressOver()
    {
        var update = EntryGuard.Apply(Media(ListStatus.Completed, 12), new EntryUpdate(7, Status: ListStatus.Repeating, Progress: 1));
        Assert.Equal((ListStatus.Repeating, 1), (update!.Status, update.Progress));
    }

    [Fact]
    public void ForwardChanges_PassUnchanged()
    {
        var update = new EntryUpdate(7, Status: ListStatus.Completed, Progress: 12, Repeat: 1, StartedAt: Day1, CompletedAt: Day2);
        Assert.Equal(update, EntryGuard.Apply(Media(ListStatus.Current, 11), update));
    }

    // ---- End to end, both trackers -----------------------------------------

    private static EntryUpdate? Hostile(TrackerMedia media, MappingTarget target, SeriesSnapshot snapshot, PlanOptions options)
        => new(media.ID, Status: ListStatus.Current, Progress: 1, Repeat: 0, StartedAt: new FuzzyDate(2000, 1, 1), CompletedAt: FuzzyDate.None);

    [Fact]
    public async Task Anilist_NothingIsLowered_EvenWhenARuleAsksForIt()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 12, Status = "COMPLETED", Progress = 12, Repeat = 2, StartedAt = Day1, CompletedAt = Day2 };
        var sync = new SyncService(client, new FakeMappings(new() { [10] = [MappingTarget.Identity(100)] }), () => new TrackerSyncConfiguration(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { Planner = Hostile };

        var outcome = await sync.SyncAccountAsync(new TrackerAccount(FakeAnilist.Token, false, true), "user", Make.Snapshot(10, [1], 1), TestContext.Current.CancellationToken);

        Assert.Equal([SyncOutcome.UpToDate], outcome);
        Assert.Empty(fake.Mutations);
        Assert.Equal(("COMPLETED", 12, 2, Day1, Day2), (fake.Media[100].Status, fake.Media[100].Progress, fake.Media[100].Repeat, fake.Media[100].StartedAt, fake.Media[100].CompletedAt));
    }

    [Fact]
    public async Task Mal_NothingIsLowered_EvenWhenARuleAsksForIt()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12, Status = "completed", Watched = 12, Times = 2, StartDate = "2025-01-02", FinishDate = "2026-03-04" };
        var mappings = new ProviderMappings(new() { [TrackerIDs.MyAnimeList] = new() { [10] = [MappingTarget.Identity(5100)] } });
        var sync = new SyncService(client, mappings, () => new TrackerSyncConfiguration(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { Planner = Hostile };

        var outcome = await sync.SyncAccountAsync(new TrackerAccount(FakeMal.Token, false, true), "user", Make.Snapshot(10, [1], 1), TestContext.Current.CancellationToken);

        Assert.Equal([SyncOutcome.UpToDate], outcome);
        Assert.Empty(fake.Patches);
        Assert.Equal(("completed", 12, 2, "2025-01-02", "2026-03-04"), (fake.Media[5100].Status, fake.Media[5100].Watched, fake.Media[5100].Times, fake.Media[5100].StartDate, fake.Media[5100].FinishDate));
    }

    [Fact]
    public async Task BothTrackers_ExistingStartDate_IsNotSent()
    {
        var (anilist, anilistFake) = Make.Client();
        anilistFake.Media[100] = new() { Episodes = 12, Status = "CURRENT", Progress = 2, StartedAt = Day1 };
        await Make.Sync(anilist, new FakeMappings(new() { [10] = [MappingTarget.Identity(100)] })).SyncAccountAsync(new TrackerAccount(FakeAnilist.Token, false, false), "user", Make.Snapshot(10, [1, 2, 3], 3), TestContext.Current.CancellationToken);
        var mutation = Assert.Single(anilistFake.Mutations);
        Assert.DoesNotContain("startedAt", mutation["query"]!.GetValue<string>());
        Assert.Equal(Day1, anilistFake.Media[100].StartedAt);

        var (mal, malFake) = MalMake.Client();
        malFake.Media[5100] = new() { Episodes = 12, Status = "watching", Watched = 2, StartDate = "2025-01-02" };
        var mappings = new ProviderMappings(new() { [TrackerIDs.MyAnimeList] = new() { [10] = [MappingTarget.Identity(5100)] } });
        await Make.Sync(mal, mappings).SyncAccountAsync(new TrackerAccount(FakeMal.Token, false, false), "user", Make.Snapshot(10, [1, 2, 3], 3), TestContext.Current.CancellationToken);
        var patch = Assert.Single(malFake.Patches);
        Assert.False(patch.Form.ContainsKey("start_date"));
        Assert.Equal("2025-01-02", malFake.Media[5100].StartDate);
    }

    // ---- Only the fields being changed --------------------------------------

    public static TheoryData<EntryUpdate> Updates() =>
    [
        new EntryUpdate(7, Progress: 3),
        new EntryUpdate(7, Status: ListStatus.Current, Progress: 1, StartedAt: Day1),
        new EntryUpdate(7, Status: ListStatus.Completed, Progress: 12, Repeat: 2, CompletedAt: Day2),
        new EntryUpdate(7, Status: ListStatus.Repeating, Progress: 1),
        new EntryUpdate(7, Status: ListStatus.Current, Private: true),
        new EntryUpdate(7, StartedAt: FuzzyDate.None, CompletedAt: FuzzyDate.None),
    ];

    [Theory]
    [MemberData(nameof(Updates))]
    public void Saves_NeverTouchPrivateHiddenNotesScoreOrCustomLists(EntryUpdate update)
    {
        var (query, variables) = AnilistClient.BuildSaveMutation(update);
        var arguments = query[query.IndexOf("SaveMediaListEntry(", StringComparison.Ordinal)..];
        arguments = arguments[..arguments.IndexOf(')')];
        foreach (var field in new[] { "hiddenFromStatusLists", "notes", "score", "customLists", "advancedScores", "priority" })
            Assert.DoesNotContain(field, arguments, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(update.Private is null, !arguments.Contains("private"));

        var form = MalClient.BuildUpdateForm(update);
        foreach (var field in new[] { "score", "tags", "comments", "priority", "rewatch_value", "private" })
            Assert.DoesNotContain(form, f => f.Key == field);
    }

    [Fact]
    public void MakeNewEntriesPrivate_OnlyOnCreate()
    {
        var whole = MappingTarget.Identity(7);
        var create = SyncRules.Plan(new TrackerMedia(7, 12, null), whole, Make.Snapshot(1, [1], 1), new PlanOptions(MakeNewEntriesPrivate: true));
        Assert.True(create!.Private);
        Assert.Null(SyncRules.Plan(new TrackerMedia(7, 12, null), whole, Make.Snapshot(1, [1], 1), new PlanOptions())!.Private);
        // An existing entry's flag is never sent, whatever asks for it.
        Assert.Null(EntryGuard.Apply(Media(ListStatus.Current, 1), new EntryUpdate(7, Progress: 2, Private: true))!.Private);
    }

    [Fact]
    public async Task Anilist_NewEntryIsPrivate_WhenTheUserAsks()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 12 };
        await Make.Sync(client, new FakeMappings(new() { [10] = [MappingTarget.Identity(100)] })).SyncAccountAsync(new TrackerAccount(FakeAnilist.Token, false, false, MakeNewEntriesPrivate: true), "user", Make.Snapshot(10, [1], 1), TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(fake.Mutations)["variables"]!["private"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Mal_ReadsWithNsfw()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[1] = new() { Episodes = 1 };
        await client.GetMediaAsync(FakeMal.Token, 1, TestContext.Current.CancellationToken);
        Assert.Contains("nsfw=true", fake.Requests[0].Uri.Query);
    }
}
