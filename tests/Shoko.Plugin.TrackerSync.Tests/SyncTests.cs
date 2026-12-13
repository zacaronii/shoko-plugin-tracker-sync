// SPDX-License-Identifier: GPL-3.0-only
using System.Net;

namespace Shoko.Plugin.TrackerSync.Tests;

public class SyncServiceTests
{
    private static FakeMappings Mappings() => new(new()
    {
        [10] = [MappingTarget.Identity(100)],
        [30] = [new MappingTarget(300, 1, 12, 1), new MappingTarget(301, 13, null, 1)],
        [90] = [MappingTarget.Identity(999)],
    });

    [Fact]
    public async Task Sends_ProgressAndStatus()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 12, Status = "PLANNING" };

        var outcome = await Make.Sync(client, Mappings()).SyncAsync(Make.Settings(), "user", Make.Snapshot(10, [1, 2], 2), TestContext.Current.CancellationToken);

        Assert.Equal([SyncOutcome.Sent], outcome);
        Assert.Equal("CURRENT", fake.Media[100].Status);
        Assert.Equal(2, fake.Media[100].Progress);
    }

    [Fact]
    public async Task Mutation_NeverCarriesAScore()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 2 };

        await Make.Sync(client, Mappings()).SyncAsync(Make.Settings(), "user", Make.Snapshot(10, [1, 2], 2), TestContext.Current.CancellationToken);

        var mutation = Assert.Single(fake.Mutations);
        Assert.DoesNotContain("score", mutation.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("COMPLETED", fake.Media[100].Status);
    }

    [Fact]
    public async Task Releasing_IsNotCompleted()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 2, MediaStatus = "RELEASING" };
        await Make.Sync(client, Mappings()).SyncAsync(Make.Settings(), "user", Make.Snapshot(10, [1, 2], 2), TestContext.Current.CancellationToken);
        Assert.Equal(("CURRENT", 2), (fake.Media[100].Status, fake.Media[100].Progress));
    }

    [Fact]
    public async Task DryRun_ReadsButSendsNothing()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 12, Status = "CURRENT", Progress = 1 };
        var logger = new ListLogger();

        var outcome = await Make.Sync(client, Mappings(), logger: logger).SyncAsync(Make.Settings(dryRun: true), "user", Make.Snapshot(10, [1, 2, 3], 3), TestContext.Current.CancellationToken);

        Assert.Equal([SyncOutcome.DryRun], outcome);
        Assert.Empty(fake.Mutations);
        Assert.Equal(1, fake.Media[100].Progress);
        Assert.Contains(logger.Lines, l => l.Contains("Dry run") && l.Contains("progress=3"));
        Assert.DoesNotContain(logger.Lines, l => l.Contains(FakeAnilist.Token));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData(FakeAnilist.Token, false)]
    public async Task MissingTokenOrDisabled_IsANoOp(string? token, bool enabled)
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 12 };
        var mappings = Mappings();

        var outcome = await Make.Sync(client, mappings).SyncAsync(Make.Settings(token: token, enabled: enabled), "user", Make.Snapshot(10, [1], 1), TestContext.Current.CancellationToken);

        Assert.Equal([SyncOutcome.Inactive], outcome);
        Assert.Empty(fake.Requests);
        Assert.Equal(0, mappings.Calls);
    }

    [Fact]
    public async Task NoSettings_IsANoOp()
    {
        var (client, fake) = Make.Client();
        Assert.Equal([SyncOutcome.Inactive], await Make.Sync(client, Mappings()).SyncAsync(null, "user", Make.Snapshot(10, [1], 1), TestContext.Current.CancellationToken));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task NeverDecreases()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 12, Status = "CURRENT", Progress = 8 };

        var outcome = await Make.Sync(client, Mappings()).SyncAsync(Make.Settings(), "user", Make.Snapshot(10, [1, 2, 3], 3), TestContext.Current.CancellationToken);

        Assert.Equal([SyncOutcome.UpToDate], outcome);
        Assert.Empty(fake.Mutations);
        Assert.Equal(8, fake.Media[100].Progress);
    }

    [Fact]
    public async Task UnmappedSeries_SendsNothing()
    {
        var (client, fake) = Make.Client();
        Assert.Equal([SyncOutcome.NoTarget], await Make.Sync(client, Mappings()).SyncAsync(Make.Settings(), "user", Make.Snapshot(77, [1], 1), TestContext.Current.CancellationToken));
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task SplitSeries_OnlyTheEntryTheEpisodeFallsInIsUpdated()
    {
        var (client, fake) = Make.Client();
        fake.Media[300] = new() { Episodes = 12, Status = "COMPLETED", Progress = 12 };
        fake.Media[301] = new() { Episodes = 12 };

        await Make.Sync(client, Mappings()).SyncAsync(Make.Settings(), "user", Make.Snapshot(30, Enumerable.Range(1, 15), 15), TestContext.Current.CancellationToken);

        var mutation = Assert.Single(fake.Mutations);
        Assert.Equal(301, mutation["variables"]!["mediaId"]!.GetValue<int>());
        Assert.Equal(3, fake.Media[301].Progress);
    }

    [Fact]
    public async Task ShokoLink_IsUsedBeforeTheMapping()
    {
        var (client, fake) = Make.Client();
        fake.Media[555] = new() { Episodes = 12 };

        await Make.Sync(client, Mappings()).SyncAsync(Make.Settings(), "user", Make.Snapshot(90, [1], 1, links: [555]), TestContext.Current.CancellationToken);

        Assert.Equal(1, fake.Media[555].Progress);
        Assert.DoesNotContain(fake.Requests, r => r["variables"]!["id"]?.GetValue<int>() == 999);
    }

    [Fact]
    public async Task ShokoLinksTheFirstCour_SecondCourEpisodeIsSentToTheSecondEntry()
    {
        var (client, fake) = Make.Client();
        fake.Media[300] = new() { Episodes = 12, Status = "COMPLETED", Progress = 12 };
        fake.Media[301] = new() { Episodes = 12 };

        var outcome = await Make.Sync(client, Mappings()).SyncAsync(Make.Settings(), "user", Make.Snapshot(30, Enumerable.Range(1, 13), 13, links: [300]), TestContext.Current.CancellationToken);

        Assert.Equal([SyncOutcome.Sent], outcome);
        Assert.Equal(1, fake.Media[301].Progress);
    }

    [Fact]
    public async Task Special_GoesToTheSpecialsTarget_NeverToShokosLinkOrTheRegularOne()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 12 };
        fake.Media[101] = new() { Episodes = 1 };
        var mappings = new ProviderMappings(new()
        {
            [TrackerIDs.Anilist] = new() { [10] = [MappingTarget.Identity(100)] },
            ["anilist:S"] = new() { [10] = [new MappingTarget(101, 1, 1, 1) { Scope = EpisodeScope.Special }] },
        });
        var special = Make.Snapshot(10, [1], 1, links: [100]) with { Scope = EpisodeScope.Special };

        Assert.Equal([SyncOutcome.Sent], await Make.Sync(client, mappings).SyncAsync(Make.Settings(), "user", special, TestContext.Current.CancellationToken));
        Assert.Equal(("COMPLETED", 1), (fake.Media[101].Status, fake.Media[101].Progress));
        Assert.Null(fake.Media[100].Status);

        // An unmapped special is skipped, not sent to the series' own entry.
        var unmapped = Make.Snapshot(10, [2], 2, links: [100]) with { Scope = EpisodeScope.Special };
        Assert.Equal([SyncOutcome.NoTarget], await Make.Sync(client, mappings).SyncAsync(Make.Settings(), "user", unmapped, TestContext.Current.CancellationToken));
        Assert.Null(fake.Media[100].Status);
    }

    [Fact]
    public async Task SpecialMappedToTheLastEpisode_WatchedAlone_DoesNotCompleteTheEntry()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 13, Status = "CURRENT", Progress = 2 };
        var mappings = new ProviderMappings(new()
        {
            [TrackerIDs.Anilist] = new() { [10] = [new MappingTarget(100, 1, 12, 1)] },
            ["anilist:S"] = new() { [10] = [new MappingTarget(100, 1, 1, 13) { Scope = EpisodeScope.Special }] },
        });
        var special = Make.Snapshot(10, [1], 1) with { Scope = EpisodeScope.Special };

        await Make.Sync(client, mappings).SyncAsync(Make.Settings(), "user", special, TestContext.Current.CancellationToken);

        Assert.Equal(("CURRENT", 2), (fake.Media[100].Status, fake.Media[100].Progress));
    }

    [Fact]
    public async Task MappedIDMissingOnAnilist()
    {
        var (client, _) = Make.Client();
        Assert.Equal([SyncOutcome.NotOnTracker], await Make.Sync(client, Mappings()).SyncAsync(Make.Settings(), "user", Make.Snapshot(10, [1], 1), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RefusedToken_IsNotTransient()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 12 };

        var ex = await Assert.ThrowsAsync<TrackerAuthException>(() => Make.Sync(client, Mappings()).SyncAsync(Make.Settings(token: "wrong"), "user", Make.Snapshot(10, [1], 1), TestContext.Current.CancellationToken));
        Assert.False(ex.IsTransient);
        Assert.Single(fake.Requests);
    }
}

public class ClientTests
{
    [Fact]
    public async Task TooManyRequests_WaitsAndTriesAgain()
    {
        var (client, fake) = Make.Client();
        fake.Media[100] = new() { Episodes = 12 };
        fake.Interjections.Enqueue(() =>
        {
            var response = FakeAnilist.Json("""{"errors":[{"message":"Too Many Requests.","status":429}]}""", HttpStatusCode.TooManyRequests);
            response.Headers.Add("Retry-After", "2");
            return response;
        });

        var media = await client.GetMediaAsync(FakeAnilist.Token, 100, TestContext.Current.CancellationToken);

        Assert.NotNull(media);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public async Task ServerErrors_GiveUpAsTransient()
    {
        var (client, fake) = Make.Client();
        for (var i = 0; i < AnilistClient.MaxAttempts; i++)
            fake.Interjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var ex = await Assert.ThrowsAsync<TrackerException>(() => client.GetMediaAsync(FakeAnilist.Token, 100, TestContext.Current.CancellationToken));
        Assert.True(ex.IsTransient);
        Assert.Equal(AnilistClient.MaxAttempts, fake.Requests.Count);
    }

    [Theory]
    [InlineData(403, "<html>Attention Required!</html>")]
    [InlineData(401, "<html>Attention Required!</html>")]
    [InlineData(200, "<html>Maintenance</html>")]
    [InlineData(200, "[]")]
    [InlineData(200, "{}")]
    [InlineData(403, """{"data":null,"errors":[{"message":"The AniList API has been temporarily disabled.","status":403}]}""")]
    [InlineData(200, """{"data":null,"errors":[{"message":"Internal Server Error","status":500}]}""")]
    public async Task AnswerThatMayPass_IsTransient_AndNoRefusedToken(int status, string body)
    {
        var (client, fake) = Make.Client();
        fake.Interjections.Enqueue(() => FakeAnilist.Json(body, (HttpStatusCode)status));
        var ex = await Assert.ThrowsAsync<TrackerException>(() => client.GetMediaAsync(FakeAnilist.Token, 100, TestContext.Current.CancellationToken));
        Assert.True(ex.IsTransient);
    }

    [Fact]
    public async Task ValidationError_IsFinal()
    {
        var (client, fake) = Make.Client();
        fake.Interjections.Enqueue(() => FakeAnilist.Json("""{"data":null,"errors":[{"message":"validation","status":400}]}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<TrackerException>(() => client.GetMediaAsync(FakeAnilist.Token, 100, TestContext.Current.CancellationToken));
        Assert.False(ex.IsTransient);
    }

    [Fact]
    public void Mutation_HasOnlyTheFieldsBeingSet()
    {
        var (query, variables) = AnilistClient.BuildSaveMutation(new EntryUpdate(7, Progress: 3));
        Assert.Contains("progress: $progress", query);
        Assert.DoesNotContain("status", query.Replace("id status progress repeat", ""));
        Assert.DoesNotContain("score", query, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, variables.Count);
    }

    [Fact]
    public async Task Gate_SpacesRequests()
    {
        var waits = new List<TimeSpan>();
        var gate = new RequestGate(() => 30, TimeProvider.System, (wait, _) => { waits.Add(wait); return Task.CompletedTask; });
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        var wait = Assert.Single(waits);
        Assert.InRange(wait.TotalSeconds, 1.5, 2.0);
    }

    [Fact]
    public void AnilistLimit_Defaults25_CappedAt30()
    {
        Assert.Equal(25, new TrackerSyncConfiguration().RequestsPerMinute);
        Assert.Equal(25, new TrackerSyncConfiguration().AnilistRequestsPerMinute);
        Assert.Equal(30, new TrackerSyncConfiguration { RequestsPerMinute = 90 }.AnilistRequestsPerMinute);
    }

    [Fact]
    public async Task Gate_PauseAskedWhileWaiting_IsWaitedOutToo()
    {
        var clock = new ManualClock();
        var waits = new List<TimeSpan>();
        RequestGate? gate = null;
        gate = new RequestGate(() => 30, clock, (wait, _) =>
        {
            // Another request got a 429 while this one waited for its slot.
            if (waits.Count is 0)
                gate!.PauseFor(TimeSpan.FromSeconds(10));
            waits.Add(wait);
            clock.Now += wait;
            return Task.CompletedTask;
        });
        var start = clock.Now;
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(clock.Now - start >= TimeSpan.FromSeconds(10), $"waited only {clock.Now - start}");
    }

    [Fact]
    public async Task Gate_ConcurrentPauses_TheLongestWins()
    {
        var clock = new ManualClock();
        TimeSpan? waited = null;
        var gate = new RequestGate(() => 30, clock, (wait, _) => { waited ??= wait; clock.Now += wait; return Task.CompletedTask; });
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        Parallel.For(1, 2001, i => gate.PauseFor(TimeSpan.FromMilliseconds(i * 10)));
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.FromSeconds(20), waited);
    }

    [Fact]
    public async Task RateLimitRemainingZero_HoldsTheNextRequestUntilTheReset()
    {
        var clock = new ManualClock();
        var waits = new List<TimeSpan>();
        var fake = new FakeAnilist();
        var http = new HttpClient(fake);
        var gate = new RequestGate(() => 90, clock, (wait, _) => { waits.Add(wait); clock.Now += wait; return Task.CompletedTask; });
        var client = new AnilistClient(() => http, gate, Make.NoDelay, clock);
        fake.Media[100] = new() { Episodes = 12 };
        fake.Interjections.Enqueue(() =>
        {
            var response = FakeAnilist.Json("""{"data":{"Media":{"id":100,"episodes":12,"status":"FINISHED","mediaListEntry":null}}}""");
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", (clock.Now + TimeSpan.FromSeconds(42)).ToUnixTimeSeconds().ToString());
            return response;
        });

        await client.GetMediaAsync(FakeAnilist.Token, 100, TestContext.Current.CancellationToken);
        await client.GetMediaAsync(FakeAnilist.Token, 100, TestContext.Current.CancellationToken);

        Assert.Equal(TimeSpan.FromSeconds(42), Assert.Single(waits));
    }
}
