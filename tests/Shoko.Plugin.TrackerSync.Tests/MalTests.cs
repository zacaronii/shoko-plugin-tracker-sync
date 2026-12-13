// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;

namespace Shoko.Plugin.TrackerSync.Tests;

public class MalClientTests
{
    private static ProviderMappings Mappings() => new(new()
    {
        [TrackerIDs.MyAnimeList] = new()
        {
            [10] = [MappingTarget.Identity(5100)],
        },
    });

    private static TrackerAccount Account(bool dryRun = false, bool rewatches = false, bool resume = false) => new(FakeMal.Token, dryRun, rewatches, ResumePausedDropped: resume);

    private static Task<IReadOnlyList<SyncOutcome>> Sync(MalClient client, TrackerAccount account, IEnumerable<int> watched, int trigger, bool repeat = false, ListLogger? log = null)
        => Make.Sync(client, Mappings(), logger: log).SyncAccountAsync(account, "user", Make.Snapshot(10, watched, trigger, repeat), TestContext.Current.CancellationToken);

    [Fact]
    public async Task NoMapping_UsesTheMalIDFromShokosAnilistData()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[58518] = new() { Episodes = 12 };
        var snapshot = Make.Snapshot(20, [1, 2], 2) with { LinkedMalIDs = [58518] };

        var outcomes = await Make.Sync(client, Mappings()).SyncAccountAsync(Account(), "user", snapshot, TestContext.Current.CancellationToken);

        Assert.Equal([SyncOutcome.Sent], outcomes);
        Assert.Equal(2, fake.Media[58518].Watched);
    }

    [Fact]
    public async Task Mapping_WinsOverTheMalIDFromShokosAnilistData()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12 };
        fake.Media[9999] = new() { Episodes = 12 };
        var snapshot = Make.Snapshot(10, [1], 1) with { LinkedMalIDs = [9999] };

        await Make.Sync(client, Mappings()).SyncAccountAsync(Account(), "user", snapshot, TestContext.Current.CancellationToken);

        Assert.Equal(1, fake.Media[5100].Watched);
        Assert.Null(fake.Media[9999].Status);
    }

    [Fact]
    public async Task ShokoLinksOff_LeavesMalWithNoTarget()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[58518] = new() { Episodes = 12 };
        var snapshot = Make.Snapshot(20, [1], 1) with { LinkedMalIDs = [58518] };

        var outcomes = await Make.Sync(client, Mappings(), new TrackerSyncConfiguration { UseShokoLinks = false }).SyncAccountAsync(Account(), "user", snapshot, TestContext.Current.CancellationToken);

        Assert.Equal([SyncOutcome.NoTarget], outcomes);
        Assert.Null(fake.Media[58518].Status);
    }

    [Fact]
    public async Task GetMedia_ReadsTheListStatus()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[1] = new() { Episodes = 12, Status = "completed", Watched = 12, Rewatching = true, Times = 2 };
        fake.Media[2] = new() { Episodes = 0 };

        var rewatching = await client.GetMediaAsync(FakeMal.Token, 1, TestContext.Current.CancellationToken);
        var none = await client.GetMediaAsync(FakeMal.Token, 2, TestContext.Current.CancellationToken);
        var missing = await client.GetMediaAsync(FakeMal.Token, 3, TestContext.Current.CancellationToken);

        Assert.Equal(new TrackerEntry(ListStatus.Repeating, 12, 2, FuzzyDate.None, FuzzyDate.None), rewatching!.Entry);
        Assert.Equal(12, rewatching.Episodes);
        Assert.Null(none!.Entry);
        Assert.Null(none.Episodes);
        Assert.Null(missing);
        Assert.Contains("my_list_status", fake.Requests[0].Uri.Query);
    }

    [Fact]
    public async Task PlanToWatch_BecomesWatching_WithProgress()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12, Status = "plan_to_watch" };

        Assert.Equal([SyncOutcome.Sent], await Sync(client, Account(), [1, 2, 3], 3));

        var patch = Assert.Single(fake.Patches);
        Assert.Equal("watching", patch.Form["status"]);
        Assert.Equal("3", patch.Form["num_watched_episodes"]);
        Assert.Equal("watching", fake.Media[5100].Status);
        Assert.Equal(3, fake.Media[5100].Watched);
    }

    [Fact]
    public async Task NoEntry_IsAdded()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12 };
        await Sync(client, Account(), [1], 1);
        Assert.Equal("watching", fake.Media[5100].Status);
        Assert.Equal(1, fake.Media[5100].Watched);
    }

    [Fact]
    public async Task Progress_IsNeverLowered()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12, Status = "watching", Watched = 8 };

        Assert.Equal([SyncOutcome.UpToDate], await Sync(client, Account(), [1, 2, 3], 3));
        Assert.Empty(fake.Patches);
        Assert.Equal(8, fake.Media[5100].Watched);
    }

    [Fact]
    public async Task LastEpisode_Completes_AndNeverSendsAScore()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 3, Status = "watching", Watched = 2 };

        await Sync(client, Account(), [1, 2, 3], 3);

        var patch = Assert.Single(fake.Patches);
        Assert.Equal("completed", patch.Form["status"]);
        Assert.Equal("false", patch.Form["is_rewatching"]);
        Assert.False(patch.Form.ContainsKey("score"));
        Assert.Equal("completed", fake.Media[5100].Status);
        Assert.Equal(3, fake.Media[5100].Watched);
    }

    [Fact]
    public async Task CurrentlyAiring_StaysWatching_AtTheKnownCount()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 3, Status = "watching", Watched = 2, AiringStatus = "currently_airing" };
        await Sync(client, Account(), [1, 2, 3], 3);
        Assert.Equal(("watching", 3), (fake.Media[5100].Status, fake.Media[5100].Watched));
        Assert.Contains("status", fake.Requests[0].Uri.Query.Replace("my_list_status", ""));
    }

    [Fact]
    public async Task OnHold_BecomesWatching_WhenProgressGoesUp()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12, Status = "on_hold", Watched = 1 };
        await Sync(client, Account(resume: true), [1, 2], 2);
        Assert.Equal("watching", fake.Media[5100].Status);

        fake.Media[5100] = new() { Episodes = 12, Status = "on_hold", Watched = 2 };
        await Sync(client, Account(), [1, 2, 3], 3);
        Assert.Equal(("on_hold", 3), (fake.Media[5100].Status, fake.Media[5100].Watched));
    }

    [Fact]
    public async Task Completed_IsLeftAlone_WhenRewatchesAreOff()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 3, Status = "completed", Watched = 3 };

        Assert.Equal([SyncOutcome.UpToDate], await Sync(client, Account(), [1, 2, 3], 1, repeat: true));
        Assert.Empty(fake.Patches);
        Assert.False(fake.Media[5100].Rewatching);
    }

    [Fact]
    public async Task Rewatch_SetsIsRewatching_ThenFinishesIt()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 3, Status = "completed", Watched = 3, Times = 1 };

        await Sync(client, Account(rewatches: true), [1, 2, 3], 1, repeat: true);
        Assert.True(fake.Media[5100].Rewatching);
        Assert.Equal("completed", fake.Media[5100].Status);
        Assert.Equal(1, fake.Media[5100].Watched);

        await Sync(client, Account(rewatches: true), [1, 2, 3], 2, repeat: true);
        Assert.Equal(2, fake.Media[5100].Watched);
        await Sync(client, Account(rewatches: true), [1, 2, 3], 3, repeat: true);
        Assert.False(fake.Media[5100].Rewatching);
        Assert.Equal(2, fake.Media[5100].Times);
        Assert.Equal(3, fake.Media[5100].Watched);
        Assert.All(fake.Patches, p => Assert.False(p.Form.ContainsKey("score")));
    }

    [Fact]
    public async Task DryRun_ReadsButSendsNothing()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12, Status = "watching", Watched = 1 };
        var log = new ListLogger();

        Assert.Equal([SyncOutcome.DryRun], await Sync(client, Account(dryRun: true), [1, 2], 2, log: log));
        Assert.Empty(fake.Patches);
        Assert.Contains(log.Lines, l => l.Contains("Dry run") && l.Contains("MyAnimeList") && l.Contains("progress=2"));
        Assert.DoesNotContain(log.Lines, l => l.Contains(FakeMal.Token));
    }

    [Fact]
    public async Task UsesOnlyMalTargets_NotShokoAnilistLinks()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12 };
        // The AniList link 100 must not be sent to MAL as a MAL ID.
        var outcome = await Make.Sync(client, Mappings()).SyncAccountAsync(Account(), "user", Make.Snapshot(10, [1], 1, links: [100]), TestContext.Current.CancellationToken);
        Assert.Equal([SyncOutcome.Sent], outcome);
        Assert.Contains(fake.Requests, r => r.Uri.AbsolutePath == "/v2/anime/5100");
        Assert.DoesNotContain(fake.Requests, r => r.Uri.AbsolutePath == "/v2/anime/100");
    }

    [Fact]
    public async Task RefusedToken_IsAnAuthFailure()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12 };
        await Assert.ThrowsAsync<TrackerAuthException>(() => Sync(client, new TrackerAccount("wrong", false, false), [1], 1));
    }

    [Fact]
    public async Task ServerError_IsRetriedThenTransient()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12 };
        for (var i = 0; i < AnilistClient.MaxAttempts; i++)
            fake.Interjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var ex = await Assert.ThrowsAsync<TrackerException>(() => Sync(client, Account(), [1], 1));
        Assert.True(ex.IsTransient);
    }

    [Theory]
    [InlineData(403, "<html>Forbidden</html>")]
    [InlineData(200, "<html>Maintenance</html>")]
    [InlineData(200, "")]
    public async Task AnswerThatIsNotMals_IsTransient_NeverAMissingAnime(int status, string body)
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12 };
        fake.Interjections.Enqueue(() => FakeMal.Json(body, (HttpStatusCode)status));
        var ex = await Assert.ThrowsAsync<TrackerException>(() => Sync(client, Account(), [1], 1));
        Assert.True(ex.IsTransient);
    }

    [Fact]
    public async Task EntryWithAnUnknownStatus_KeepsItsProgress()
    {
        var (client, fake) = MalMake.Client();
        fake.Media[5100] = new() { Episodes = 12, Status = "something_new", Watched = 8 };
        await Sync(client, Account(), [1, 2], 2);
        Assert.Equal(("something_new", 8), (fake.Media[5100].Status, fake.Media[5100].Watched));
        Assert.Null((await client.GetListAsync(FakeMal.Token, TestContext.Current.CancellationToken))[5100].Entry!.Status);
    }

    [Fact]
    public async Task TooManyRequests_RetryAfterAsAnHttpDate_IsHonoured()
    {
        var clock = new ManualClock();
        var waits = new List<TimeSpan>();
        var fake = new FakeMal();
        var http = new HttpClient(fake);
        var gate = new RequestGate(() => 60, clock, (wait, _) => { waits.Add(wait); clock.Now += wait; return Task.CompletedTask; });
        var client = new MalClient(() => http, gate, Make.NoDelay, clock);
        fake.Media[5100] = new() { Episodes = 12 };
        fake.Interjections.Enqueue(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", (clock.Now + TimeSpan.FromSeconds(30)).ToString("R"));
            return response;
        });

        Assert.NotNull(await client.GetMediaAsync(FakeMal.Token, 5100, TestContext.Current.CancellationToken));
        Assert.Contains(TimeSpan.FromSeconds(30), waits);
    }

    [Fact]
    public async Task Gate_SpacesMalRequestsAboutOneASecond()
    {
        var clock = new ManualClock();
        var waits = new List<TimeSpan>();
        var gate = new RequestGate(() => 60, clock, (wait, _) => { waits.Add(wait); clock.Now += wait; return Task.CompletedTask; });
        for (var i = 0; i < 3; i++)
            await gate.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)], waits);
    }
}

public class MalRefreshTests
{
    private static (MalAccountSource Source, FakeMal Fake, MemoryStore Store, ManualClock Clock, ListLogger Log) Setup(TimeSpan expiresIn)
    {
        var clock = new ManualClock();
        var (client, fake) = MalMake.Client(clock);
        var store = new MemoryStore();
        store.Data[1] = new() { MalEnabled = true, MalAccessToken = FakeMal.Token, MalRefreshToken = FakeMal.RefreshToken, MalTokenExpiresAt = clock.Now + expiresIn };
        var log = new ListLogger();
        var config = MalMake.Config();
        return (new MalAccountSource(client, store, () => config, clock, log), fake, store, clock, log);
    }

    private static readonly Shoko.Abstractions.User.IUser User = MalMake.User(1, "alice");

    [Fact]
    public async Task FreshToken_IsUsedWithoutRefreshing()
    {
        var (source, fake, _, _, _) = Setup(TimeSpan.FromDays(20));
        var account = await source.GetAccountAsync(User, TestContext.Current.CancellationToken);
        Assert.Equal(FakeMal.Token, account!.Token);
        Assert.True(account.DryRun);
        Assert.Empty(fake.TokenRequests);
    }

    [Fact]
    public async Task ExpiringToken_IsRefreshedAndSaved()
    {
        var (source, fake, store, clock, log) = Setup(TimeSpan.FromHours(5));

        var account = await source.GetAccountAsync(User, TestContext.Current.CancellationToken);

        Assert.Equal(FakeMal.NewToken, account!.Token);
        var saved = store.Get(1);
        Assert.Equal(FakeMal.NewToken, saved.MalAccessToken);
        Assert.Equal(FakeMal.NewRefreshToken, saved.MalRefreshToken);
        Assert.Equal(clock.Now + TimeSpan.FromSeconds(2678400), saved.MalTokenExpiresAt);
        var request = Assert.Single(fake.TokenRequests);
        Assert.Equal("refresh_token", request.Form["grant_type"]);
        Assert.Equal(FakeMal.RefreshToken, request.Form["refresh_token"]);
        Assert.DoesNotContain(log.Lines, l => l.Contains(FakeMal.NewToken) || l.Contains(FakeMal.NewRefreshToken) || l.Contains(FakeMal.RefreshToken));
    }

    [Fact]
    public async Task ExpiredToken_IsRefreshed()
    {
        var (source, _, _, _, _) = Setup(TimeSpan.FromDays(-3));
        Assert.Equal(FakeMal.NewToken, (await source.GetAccountAsync(User, TestContext.Current.CancellationToken))!.Token);
    }

    [Fact]
    public async Task RefusedRefresh_Disconnects_LogsOnce_AndStops()
    {
        var (source, fake, store, _, log) = Setup(TimeSpan.FromHours(1));
        fake.ValidRefreshToken = "something-else";

        Assert.Null(await source.GetAccountAsync(User, TestContext.Current.CancellationToken));
        Assert.Null(await source.GetAccountAsync(User, TestContext.Current.CancellationToken));
        Assert.False(source.IsActive(User));

        var saved = store.Get(1);
        Assert.Null(saved.MalAccessToken);
        Assert.Null(saved.MalRefreshToken);
        Assert.StartsWith("Reconnect needed", saved.MalStatus);
        Assert.Contains("invalid_grant", saved.MalStatus);
        Assert.Single(fake.TokenRequests);
        Assert.Single(log.Lines, l => l.Contains("disconnected"));
    }

    [Fact]
    public async Task TransientRefreshFailure_KeepsTheTokens()
    {
        var (source, fake, store, _, _) = Setup(TimeSpan.FromHours(1));
        fake.TokenInterjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadGateway));

        var ex = await Assert.ThrowsAsync<TrackerException>(() => source.GetAccountAsync(User, TestContext.Current.CancellationToken));
        Assert.True(ex.IsTransient);
        Assert.Equal(FakeMal.RefreshToken, store.Get(1).MalRefreshToken);
        Assert.Null(store.Get(1).MalStatus);
    }

    public static TheoryData<int, string> UnclearAnswers() => new()
    {
        { 403, "<html>Attention Required!</html>" },
        { 404, "" },
        { 200, "<html>Down for maintenance</html>" },
        { 200, "[]" },
        { 400, "<html>Bad Request</html>" },
        { 401, """{"error":"invalid_client","message":"Client authentication failed"}""" },
        { 400, """{"error":"invalid_request","message":"The request is missing a required parameter"}""" },
    };

    [Theory]
    [MemberData(nameof(UnclearAnswers))]
    public async Task AnswerThatDoesNotRefuseTheGrant_KeepsTheTokens(int status, string body)
    {
        var (source, fake, store, _, _) = Setup(TimeSpan.FromHours(1));
        fake.TokenInterjections.Enqueue(() => FakeMal.Json(body, (HttpStatusCode)status));

        var ex = await Assert.ThrowsAnyAsync<TrackerException>(() => source.GetAccountAsync(User, TestContext.Current.CancellationToken));
        Assert.True(ex.IsTransient);
        Assert.Equal((FakeMal.Token, FakeMal.RefreshToken), (store.Get(1).MalAccessToken, store.Get(1).MalRefreshToken));

        // The next try works, and clears whatever the page said.
        Assert.Equal(FakeMal.NewToken, (await source.GetAccountAsync(User, TestContext.Current.CancellationToken))!.Token);
        Assert.Null(store.Get(1).MalStatus);
    }

    [Fact]
    public async Task RefusedClient_IsTheAdminsToFix_AndThePageSaysSo()
    {
        var (source, fake, store, _, _) = Setup(TimeSpan.FromHours(1));
        fake.TokenInterjections.Enqueue(() => FakeMal.Json("""{"error":"invalid_client"}""", HttpStatusCode.Unauthorized));
        await Assert.ThrowsAnyAsync<TrackerException>(() => source.GetAccountAsync(User, TestContext.Current.CancellationToken));
        Assert.Contains("client ID and secret", store.Get(1).MalStatus);
        Assert.True(source.IsActive(User));
    }

    [Fact]
    public async Task NoClientID_KeepsTheTokens()
    {
        var (_, _, store, clock, log) = Setup(TimeSpan.FromHours(1));
        var (client, fake) = MalMake.Client(clock);
        var source = new MalAccountSource(client, store, () => new TrackerSyncConfiguration(), clock, log);
        await Assert.ThrowsAnyAsync<TrackerException>(() => source.GetAccountAsync(User, TestContext.Current.CancellationToken));
        Assert.Equal(FakeMal.RefreshToken, store.Get(1).MalRefreshToken);
        Assert.Empty(fake.TokenRequests);
    }

    [Fact]
    public async Task RevokedToken_InLeaguesWords_Disconnects()
    {
        var (source, fake, store, _, _) = Setup(TimeSpan.FromHours(1));
        fake.TokenInterjections.Enqueue(() => FakeMal.Json("""{"error":"invalid_request","message":"The refresh token is invalid.","hint":"Token has been revoked"}""", HttpStatusCode.Unauthorized));
        Assert.Null(await source.GetAccountAsync(User, TestContext.Current.CancellationToken));
        Assert.Null(store.Get(1).MalRefreshToken);
        Assert.StartsWith("Reconnect needed", store.Get(1).MalStatus);
    }

    [Fact]
    public async Task ShokoStoppingDuringARefresh_StillSavesTheNewTokens()
    {
        var (source, fake, store, _, _) = Setup(TimeSpan.FromHours(1));
        using var stopping = new CancellationTokenSource();
        fake.TokenInterjections.Enqueue(() =>
        {
            stopping.Cancel();
            return FakeMal.Json("{\"expires_in\":2678400,\"access_token\":\"" + FakeMal.NewToken + "\",\"refresh_token\":\"" + FakeMal.NewRefreshToken + "\"}");
        });
        await source.GetAccountAsync(User, stopping.Token);
        Assert.Equal((FakeMal.NewToken, FakeMal.NewRefreshToken), (store.Get(1).MalAccessToken, store.Get(1).MalRefreshToken));
    }

    [Fact]
    public async Task Disabled_IsNoAccount()
    {
        var (source, fake, store, _, _) = Setup(TimeSpan.FromHours(1));
        store.Data[1].MalEnabled = false;
        Assert.Null(await source.GetAccountAsync(User, TestContext.Current.CancellationToken));
        Assert.Empty(fake.Requests);
    }
}

public class MalDailyRefreshTests
{
    private static (MalTokenRefresher Refresher, FakeMal Fake, MemoryStore Store, ConnectService Connect) Setup()
    {
        var clock = new ManualClock();
        var (client, fake) = MalMake.Client(clock);
        var store = new MemoryStore();
        // Alice: connected, token fresh for 20 more days. Bob: never connected MAL.
        store.Data[1] = new() { MalEnabled = false, MalAccessToken = FakeMal.Token, MalRefreshToken = FakeMal.RefreshToken, MalTokenExpiresAt = clock.Now + TimeSpan.FromDays(20) };
        store.Data[2] = new() { AccessToken = "anilist-only" };
        var config = MalMake.Config();
        var source = new MalAccountSource(client, store, () => config, clock, NullLogger.Instance);
        var users = new Moq.Mock<Shoko.Abstractions.User.Services.IUserService>();
        users.Setup(u => u.GetUsers()).Returns([MalMake.User(1, "alice"), MalMake.User(2, "bob")]);
        var connect = new ConnectService([client], () => config, store, _ => null, clock, NullLogger.Instance);
        return (new MalTokenRefresher(users.Object, source, clock, NullLogger.Instance), fake, store, connect);
    }

    [Fact]
    public async Task ConnectedUsers_AreRefreshed_WithoutASync_AndTheRotatedTokenIsSaved()
    {
        var (refresher, fake, store, _) = Setup();

        Assert.Equal(1, await refresher.RefreshAllAsync(TestContext.Current.CancellationToken));

        Assert.Single(fake.TokenRequests);
        Assert.Equal((FakeMal.NewToken, FakeMal.NewRefreshToken), (store.Get(1).MalAccessToken, store.Get(1).MalRefreshToken));
        Assert.Null(store.Get(2).MalAccessToken);
    }

    [Fact]
    public async Task RefusedRefresh_ShowsReconnectNeeded()
    {
        var (refresher, fake, store, connect) = Setup();
        fake.ValidRefreshToken = "revoked";

        Assert.Equal(0, await refresher.RefreshAllAsync(TestContext.Current.CancellationToken));

        var mal = connect.GetConnections(MalMake.User(1, "alice")).Single();
        Assert.False(mal.Connected);
        Assert.StartsWith("Reconnect needed", mal.Status);
    }

    [Fact]
    public async Task PassingFailure_KeepsTheTokens_AndNeverThrows()
    {
        var (refresher, fake, store, _) = Setup();
        fake.TokenInterjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadGateway));

        Assert.Equal(0, await refresher.RefreshAllAsync(TestContext.Current.CancellationToken));
        Assert.Equal(FakeMal.RefreshToken, store.Get(1).MalRefreshToken);
        Assert.Null(store.Get(1).MalStatus);
    }
}

public class BothTrackersTests
{
    private sealed record World(SyncQueue Queue, FakeAnilist Anilist, FakeMal Mal, FakeShoko Shoko, MemoryStore Store, ManualClock Clock)
    {
        public Dictionary<int, IReadOnlyList<MappingTarget>> MalMap { get; init; } = [];

        public PluginStateStore State { get; init; } = PluginStateStore.InMemory(NullLogger.Instance);
    }

    private static World Setup(Action<TrackerSyncUserConfiguration> settings, RecentSyncLog? recent = null, bool malMapped = true)
    {
        var config = MalMake.Config();
        var shoko = new FakeShoko();
        var clock = new ManualClock();
        shoko.Clock = clock;
        var (anilist, anilistFake) = Make.Client();
        var (mal, malFake) = MalMake.Client(clock);
        anilistFake.Media[100] = new() { Episodes = 3 };
        malFake.Media[5100] = new() { Episodes = 3 };
        var mappings = new ProviderMappings(new()
        {
            [TrackerIDs.Anilist] = new() { [10] = [MappingTarget.Identity(100)] },
            [TrackerIDs.MyAnimeList] = malMapped ? new() { [10] = [MappingTarget.Identity(5100)] } : new(),
        });
        var state = PluginStateStore.InMemory(NullLogger.Instance);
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
            SyncQueue.AnilistLane(Make.Sync(anilist, mappings, config), store, () => config, NullLogger.Instance),
            SyncQueue.MalLane(Make.Sync(mal, mappings, config), new MalAccountSource(mal, store, () => config, clock, NullLogger.Instance)),
        };
        var queue = new SyncQueue(shoko.UserData.Object, shoko.Users.Object, shoko.Metadata.Object, () => config, lanes, clock, NullLogger.Instance, state, recent);
        return new(queue, anilistFake, malFake, shoko, store, clock) { MalMap = mappings.For(TrackerIDs.MyAnimeList), State = state };
    }

    private static async Task Watch(World w, params int[] episodes)
    {
        foreach (var id in episodes)
        {
            w.Shoko.Watch(id);
            w.Queue.OnEpisodeUserDataSaved(null, w.Shoko.Saved(id));
        }

        await w.Queue.ProcessDueAsync(TestContext.Current.CancellationToken);
    }

    private static async Task Tick(World w, TimeSpan forward)
    {
        w.Clock.Now += forward;
        await w.Queue.ProcessDueAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task NoMalEntry_IsTriedAgain_AndSyncedOnceTheMappingHasIt()
    {
        var recent = new RecentSyncLog();
        var w = Setup(_ => { }, recent, malMapped: false);
        await Watch(w, 11);
        await Tick(w, TimeSpan.FromSeconds(16));

        Assert.Equal(1, w.Anilist.Media[100].Progress);
        Assert.Null(w.Mal.Media[5100].Status);
        Assert.Equal(1, w.State.MissedCount);
        Assert.Single(recent.Get(1), l => l.Tracker == "MyAnimeList" && l.Result == "no matching entry; skipped");

        // Not due yet: nothing tried.
        await Tick(w, TimeSpan.FromHours(1));
        Assert.Null(w.Mal.Media[5100].Status);

        // The mapping file gains the entry; the next try (6 h after the miss) sends it, to MAL only.
        w.MalMap[10] = [MappingTarget.Identity(5100)];
        var anilistMutations = w.Anilist.Mutations.Count;
        await Tick(w, TimeSpan.FromHours(5));
        await Tick(w, TimeSpan.FromSeconds(1));

        Assert.Equal(1, w.Mal.Media[5100].Watched);
        Assert.Equal(anilistMutations, w.Anilist.Mutations.Count);
        Assert.Equal(0, w.State.MissedCount);
        Assert.Contains(recent.Get(1), l => l.Tracker == "MyAnimeList" && l.Result.EndsWith("(entry found on a later try)"));
    }

    [Fact]
    public async Task StillNoEntry_IsTriedQuietly_AndGivenUpAfter30Days()
    {
        var recent = new RecentSyncLog();
        var w = Setup(_ => { }, recent, malMapped: false);
        await Watch(w, 11);
        await Tick(w, TimeSpan.FromSeconds(16));

        for (var i = 0; i < 4; i++)
            await Tick(w, TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));

        // Listed once, not once per try.
        Assert.Single(recent.Get(1), l => l.Tracker == "MyAnimeList" && l.Result == "no matching entry; skipped");
        Assert.Equal(1, w.State.MissedCount);

        await Tick(w, TimeSpan.FromDays(31));
        Assert.Equal(0, w.State.MissedCount);
        Assert.Equal(0, w.Queue.PendingCount);
    }

    [Fact]
    public async Task NeverSyncThisSeries_StopsTheTries()
    {
        var w = Setup(_ => { }, malMapped: false);
        await Watch(w, 11);
        await Tick(w, TimeSpan.FromSeconds(16));
        Assert.Equal(1, w.State.MissedCount);

        w.Store.Data[1].ExcludedAnidbIDs = [10];
        await Tick(w, TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));

        Assert.Equal(0, w.State.MissedCount);
        Assert.Null(w.Mal.Media[5100].Status);
    }

    [Fact]
    public async Task OneWatch_UpdatesBothTrackers()
    {
        var w = Setup(_ => { });
        await Watch(w, 11, 12);

        Assert.Single(w.Anilist.Mutations);
        Assert.Equal(2, w.Anilist.Media[100].Progress);
        Assert.Equal("CURRENT", w.Anilist.Media[100].Status);
        Assert.Single(w.Mal.Patches);
        Assert.Equal(2, w.Mal.Media[5100].Watched);
        Assert.Equal("watching", w.Mal.Media[5100].Status);
    }

    [Fact]
    public async Task DryRun_IsPerTracker()
    {
        var w = Setup(c => c.MalDryRun = true);
        await Watch(w, 11);
        Assert.Single(w.Anilist.Mutations);
        Assert.Empty(w.Mal.Patches);
        Assert.NotEmpty(w.Mal.Requests);

        var v = Setup(c => c.DryRun = true);
        await Watch(v, 11);
        Assert.Empty(v.Anilist.Mutations);
        Assert.NotEmpty(v.Anilist.Requests);
        Assert.Single(v.Mal.Patches);
    }

    [Fact]
    public async Task Enabled_IsPerTracker()
    {
        var w = Setup(c => c.Enabled = false);
        await Watch(w, 11);
        Assert.Empty(w.Anilist.Requests);
        Assert.Single(w.Mal.Patches);

        var v = Setup(c => { c.Enabled = false; c.MalEnabled = false; });
        await Watch(v, 11);
        Assert.Equal(0, v.Queue.PendingCount);
        Assert.Empty(v.Mal.Requests);
    }

    [Fact]
    public async Task MalFailure_IsRetriedForMalOnly()
    {
        var w = Setup(_ => { });
        for (var i = 0; i < AnilistClient.MaxAttempts; i++)
            w.Mal.Interjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadGateway));
        await Watch(w, 11);
        Assert.Single(w.Anilist.Mutations);
        Assert.Equal(1, w.Queue.PendingCount);
        var anilistRequests = w.Anilist.Requests.Count;

        w.Clock.Now += SyncQueue.RetryDelay;
        await w.Queue.ProcessDueAsync(TestContext.Current.CancellationToken);

        Assert.Equal(anilistRequests, w.Anilist.Requests.Count);
        Assert.Equal(1, w.Mal.Media[5100].Watched);
        Assert.Equal(0, w.Queue.PendingCount);
    }

    [Fact]
    public async Task RefusedMalToken_IsRefreshedOnceAndTriedAgain()
    {
        var w = Setup(_ => { });
        // MAL stopped taking the stored token before its expiry date.
        w.Mal.ValidToken = "revoked-elsewhere";
        await Watch(w, 11);

        Assert.Single(w.Mal.TokenRequests);
        Assert.Equal(FakeMal.NewToken, w.Store.Get(1).MalAccessToken);
        Assert.Single(w.Mal.Patches);
        Assert.Equal(1, w.Mal.Media[5100].Watched);
    }

    [Fact]
    public async Task ExcludedSeries_IsNeverSynced_AndTheRecentLogSaysSo()
    {
        var recent = new RecentSyncLog();
        var w = Setup(c => c.ExcludedAnidbIDs = [10], recent);
        await Watch(w, 11);

        Assert.Empty(w.Anilist.Requests);
        Assert.DoesNotContain(w.Mal.Requests, r => r.Uri.AbsolutePath.StartsWith("/v2/anime"));
        var rows = recent.Get(1);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal((10, "excluded; never synced"), (r.AnidbID, r.Result)));
    }

    [Fact]
    public async Task RecentLog_KeepsWhatHappened_PerTracker()
    {
        var recent = new RecentSyncLog();
        var w = Setup(_ => { }, recent);
        await Watch(w, 11);
        var rows = recent.Get(1);
        Assert.Contains(rows, r => r.Tracker == "AniList" && r.Result == "updated" && r.Episode == "1" && r.Series == "Test Anime");
        Assert.Contains(rows, r => r.Tracker == "MyAnimeList" && r.Result == "updated");
        Assert.Empty(recent.Get(2));
    }

    [Fact]
    public async Task RefusedAnilistToken_MarksAnilistDisconnected_ReconnectNeeded()
    {
        var w = Setup(c => c.AccessToken = "expired-anilist-token");
        await Watch(w, 11);

        var saved = w.Store.Get(1);
        Assert.Null(saved.AccessToken);
        Assert.StartsWith("Reconnect needed", saved.AnilistStatus);
        Assert.Equal(1, w.Mal.Media[5100].Watched);
        Assert.Equal(0, w.Queue.PendingCount);

        var connect = new ConnectService([Make.Client().Client], MalMake.Config, w.Store, _ => w.Shoko.User.Object, w.Clock, NullLogger.Instance);
        var anilist = connect.GetConnections(w.Shoko.User.Object).Single();
        Assert.False(anilist.Connected);
        Assert.StartsWith("Reconnect needed", anilist.Status);
    }

    [Fact]
    public async Task FailedRefresh_DisconnectsMal_AniListCarriesOn()
    {
        var w = Setup(c => c.MalTokenExpiresAt = DateTimeOffset.MinValue);
        w.Mal.ValidRefreshToken = "something-else";
        await Watch(w, 11);

        Assert.Single(w.Anilist.Mutations);
        Assert.Empty(w.Mal.Patches);
        Assert.Null(w.Store.Get(1).MalRefreshToken);
        Assert.Equal(0, w.Queue.PendingCount);

        // No retry storm: the next watch does not ask MAL at all.
        var tokenRequests = w.Mal.TokenRequests.Count;
        await Watch(w, 12);
        Assert.Equal(tokenRequests, w.Mal.TokenRequests.Count);
        Assert.Equal(2, w.Anilist.Media[100].Progress);
    }
}

public class MalMappingTests
{
    [Fact]
    public void MalTargets_AreReadFromTheSameFile()
    {
        const string json = """
            {
              "anidb:10:R": { "anilist:100": { "1-12": "1-12" }, "mal:5100": { "1-12": "1-12" } },
              "anidb:30:R": { "mal:301": { "13-24": "1-12" } }
            }
            """;
        var mal = AnimeMappings.Parse(json, TrackerIDs.MyAnimeList);
        Assert.Equal(5100, Assert.Single(mal.Get(10)).MediaID);
        Assert.Equal(new MappingTarget(301, 13, 24, 1), Assert.Single(mal.Get(30)));
        Assert.Empty(AnimeMappings.Parse(json).Get(30));
    }
}
