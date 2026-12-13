// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Shoko.Plugin.TrackerSync.Tests;

public class MappingTests
{
    // Shaped like anibridge-mappings v3; the IDs are made up.
    private const string Sample = """
        {
          "$meta": { "schema_version": "3.0.3" },
          "anidb:10:R": { "anilist:100": { "1-28": "1-28" }, "mal:100": { "1-28": "1-28" } },
          "anidb:10:S": { "anilist:101": { "1": "1" } },
          "anidb:20:R": { "anilist:200": { "1": "1" }, "anilist:201": { "2": "1" } },
          "anidb:30:R": { "anilist:300": { "1-12": "1-12" }, "anilist:301": { "13-": "1-" } },
          "anidb:40:R": { "anilist:400": { "1-40": "2-41" } },
          "anidb:50:R": { "anilist:500": { "1-2": "1-4|2" }, "anilist:501": { "1-2": "1,3" } },
          "anidb:60:R": { "tmdb_show:1:s1": { "1-10": "1-10" } },
          "anidb:70": null,
          "anilist:100": { "anidb:10:R": { "1-28": "1-28" } }
        }
        """;

    private static readonly AnimeMappings Parsed = AnimeMappings.Parse(Sample);

    [Fact]
    public void SingleTarget()
        => Assert.Equal([new MappingTarget(100, 1, 28, 1)], Parsed.Get(10));

    [Fact]
    public void SpecialsScope_IsLeftOut()
        => Assert.DoesNotContain(Parsed.Get(10), t => t.MediaID == 101);

    [Fact]
    public void SplitIntoSeveralEntries_OrderedByFirstEpisode()
        => Assert.Equal([new MappingTarget(200, 1, 1, 1), new MappingTarget(201, 2, 2, 1)], Parsed.Get(20));

    [Fact]
    public void OpenEndedRange()
    {
        var second = Parsed.Get(30)[1];
        Assert.Equal(new MappingTarget(301, 13, null, 1), second);
        Assert.True(second.Contains(500));
        Assert.False(second.Contains(12));
    }

    [Fact]
    public void Offset()
        => Assert.Equal([new MappingTarget(400, 1, 40, 2)], Parsed.Get(40));

    [Fact]
    public void RatioAndNonContiguousTargets_AreRead()
    {
        var targets = Parsed.Get(50);
        Assert.Equal(2, targets.Count);
        Assert.Equal(2, targets.Single(t => t.MediaID == 500).Ratio);
        Assert.Equal([new TargetSegment(1, 1), new TargetSegment(3, 3)], targets.Single(t => t.MediaID == 501).Segments!);
    }

    [Fact]
    public void SpecialsScope_IsReadOnItsOwn()
    {
        var special = Assert.Single(Parsed.Get(10, EpisodeScope.Special));
        Assert.Equal(101, special.MediaID);
        Assert.Equal(EpisodeScope.Special, special.Scope);
    }

    [Fact]
    public void NoAnilistTarget_OrNull_IsEmpty()
    {
        Assert.Empty(Parsed.Get(60));
        Assert.Empty(Parsed.Get(70));
        Assert.Empty(Parsed.Get(12345));
    }

    [Fact]
    public void OtherProvider_SameShape()
        => Assert.Equal([new MappingTarget(100, 1, 28, 1)], AnimeMappings.Parse(Sample, "mal").Get(10));

    [Fact]
    public void Count()
        => Assert.Equal(5, Parsed.Count);

    [Theory]
    [InlineData("1-12", "1-13")]
    [InlineData("1-", "1-12")]
    [InlineData("x", "1")]
    [InlineData("0", "1")]
    [InlineData("5-3", "5-3")]
    [InlineData("1-12", "1-6,8-12")]
    [InlineData("1-12", "1-6,5-11")]
    [InlineData("1-12", "1-,20-25")]
    [InlineData("1-2", "1-3|2")]
    [InlineData("1-4", "1-3|-2")]
    [InlineData("1-2", "1-4|0")]
    [InlineData("1-2", "1-4|x")]
    public void MismatchedOrBadRanges_DoNotParse(string source, string target)
        => Assert.False(AnimeMappings.TryParseRange(1, source, target, EpisodeScope.Regular, out _));

    // ---- The anibridge-mappings v3 README's own examples ------------------
    // "tmdb_show:500:s1": { "anilist:1003": { "1-12": "1-12", "14-": "13-" },
    //                       "mal:2003": { "1-12": "1-6,8-13", "13-": "14-|2" } }
    // (here with an AniDB source, which the plugin reads).
    private const string Documented = """
        {
          "anidb:500:R": {
            "anilist:1003": { "1-12": "1-12", "14-": "13-" },
            "mal:2003": { "1-12": "1-6,8-13", "13-": "14-|2" }
          }
        }
        """;

    [Fact]
    public void Documented_SourceGap_IsUnmapped()
    {
        var targets = AnimeMappings.Parse(Documented).Get(500);
        Assert.Equal([new MappingTarget(1003, 1, 12, 1), new MappingTarget(1003, 14, null, 13)], targets);
        // Source episode 13 is in neither range: it is skipped, not guessed.
        Assert.DoesNotContain(targets, t => t.Contains(13));
        var second = targets[1];
        Assert.Equal(14, SyncRules.ComputeProgress(second, Enumerable.Range(1, 15)));
    }

    [Fact]
    public void Documented_TargetGap_IsSkippedOver()
    {
        var first = AnimeMappings.Parse(Documented, "mal").Get(500)[0];
        Assert.Equal(6, SyncRules.ComputeProgress(first, Enumerable.Range(1, 6)));
        // Source 7 is target 8: target 7 is not in the source at all.
        Assert.Equal(8, SyncRules.ComputeProgress(first, Enumerable.Range(1, 7)));
        Assert.Equal(13, SyncRules.ComputeProgress(first, Enumerable.Range(1, 12)));
    }

    [Fact]
    public void Documented_Ratio_OneSourceEpisodeIsTwoTargetEpisodes()
    {
        var second = AnimeMappings.Parse(Documented, "mal").Get(500)[1];
        Assert.Equal(2, second.Ratio);
        Assert.Equal(15, SyncRules.ComputeProgress(second, [13]));
        Assert.Equal(17, SyncRules.ComputeProgress(second, [13, 14]));
        Assert.Equal(0, SyncRules.ComputeProgress(second, [14]));
    }

    [Fact]
    public void NegativeRatio_SeveralSourceEpisodesAreOneTargetEpisode()
    {
        Assert.True(AnimeMappings.TryParseRange(1, "1-4", "1-2|-2", EpisodeScope.Regular, out var target));
        Assert.Equal(0, SyncRules.ComputeProgress(target, [1]));
        Assert.Equal(1, SyncRules.ComputeProgress(target, [1, 2]));
        Assert.Equal(1, SyncRules.ComputeProgress(target, [1, 2, 3]));
        Assert.Equal(2, SyncRules.ComputeProgress(target, [1, 2, 3, 4]));
    }

    [Fact]
    public async Task Store_DownloadsOnce_ThenUsesTheCache()
    {
        var folder = Directory.CreateTempSubdirectory("tracker-sync-test");
        try
        {
            var calls = 0;
            var handler = new LambdaHandler(_ =>
            {
                calls++;
                return FakeAnilist.Json(Sample);
            });
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
            var file = Path.Combine(folder.FullName, "mappings.json");

            var store = new MappingStore(factory.Object, () => new TrackerSyncConfiguration(), file, TimeProvider.System, NullLogger.Instance);
            Assert.Equal([new MappingTarget(100, 1, 28, 1)], await store.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Equal([new MappingTarget(400, 1, 40, 2)], await store.GetAsync(40, TestContext.Current.CancellationToken));
            Assert.Equal(1, calls);

            // A new store finds the fresh file and does not download.
            var again = new MappingStore(factory.Object, () => new TrackerSyncConfiguration(), file, TimeProvider.System, NullLogger.Instance);
            Assert.NotEmpty(await again.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Equal(1, calls);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Store_FailedDownload_KeepsTheOldFile_AndNeverThrows()
    {
        var folder = Directory.CreateTempSubdirectory("tracker-sync-test");
        try
        {
            var file = Path.Combine(folder.FullName, "mappings.json");
            await File.WriteAllTextAsync(file, Sample, TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30));
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new LambdaHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway))));

            var store = new MappingStore(factory.Object, () => new TrackerSyncConfiguration(), file, TimeProvider.System, NullLogger.Instance);
            Assert.NotEmpty(await store.GetAsync(10, TestContext.Current.CancellationToken));

            // No file and no download: not "unmapped" but "not loaded", which is transient.
            var clock = new ManualClock();
            var empty = new MappingStore(factory.Object, () => new TrackerSyncConfiguration(), Path.Combine(folder.FullName, "none.json"), clock, NullLogger.Instance);
            var ex = await Assert.ThrowsAsync<MappingsUnavailableException>(() => empty.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.True(ex.IsTransient);
            await Assert.ThrowsAsync<MappingsUnavailableException>(() => empty.GetAsync(10, TestContext.Current.CancellationToken));

            // A later download that works is picked up soon.
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new LambdaHandler(_ => FakeAnilist.Json(Sample))));
            clock.Now += MappingStore.NothingLoadedBackoff;
            Assert.NotEmpty(await empty.GetAsync(10, TestContext.Current.CancellationToken));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static IHttpClientFactory Answers(Func<HttpResponseMessage> answer)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new LambdaHandler(_ => answer())));
        return factory.Object;
    }

    [Fact]
    public async Task Store_DamagedCopy_IsDownloadedAgain_WhateverItsAge()
    {
        var folder = Directory.CreateTempSubdirectory("tracker-sync-test");
        try
        {
            var file = Path.Combine(folder.FullName, "mappings.json");
            await File.WriteAllTextAsync(file, Sample[..^20], TestContext.Current.CancellationToken);
            var store = new MappingStore(Answers(() => FakeAnilist.Json(Sample)), () => new TrackerSyncConfiguration(), file, TimeProvider.System, NullLogger.Instance);
            Assert.NotEmpty(await store.GetAsync(10, TestContext.Current.CancellationToken));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Store_DownloadThatStallsHalfway_IsGivenUp_AndTheOldCopyUsed()
    {
        var folder = Directory.CreateTempSubdirectory("tracker-sync-test");
        try
        {
            var file = Path.Combine(folder.FullName, "mappings.json");
            await File.WriteAllTextAsync(file, Sample, TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30));
            var log = new ListLogger();
            var stalled = Answers(() => new HttpResponseMessage { Content = new StreamContent(new StallingStream()) });
            var store = new MappingStore(stalled, () => new TrackerSyncConfiguration(), file, TimeProvider.System, log) { DownloadLimit = TimeSpan.FromMilliseconds(50) };

            var targets = await store.GetAsync(10, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            Assert.NotEmpty(targets);
            Assert.Contains(log.Lines, l => l.Contains("not finished after"));
            Assert.Single(Directory.GetFiles(folder.FullName));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Store_JsonThatIsNoMappingFile_DoesNotReplaceTheOldCopy()
    {
        var folder = Directory.CreateTempSubdirectory("tracker-sync-test");
        try
        {
            var file = Path.Combine(folder.FullName, "mappings.json");
            await File.WriteAllTextAsync(file, Sample, TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30));
            var store = new MappingStore(Answers(() => FakeAnilist.Json("""{"message":"Down for maintenance"}""")), () => new TrackerSyncConfiguration(), file, TimeProvider.System, NullLogger.Instance);
            Assert.NotEmpty(await store.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Equal(Sample, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>A connection that died without a word: some bytes, then nothing.</summary>
    private sealed class StallingStream : MemoryStream
    {
        private bool _started;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_started)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            _started = true;
            buffer.Span[0] = (byte)'{';
            return 1;
        }

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            => await Task.Delay(Timeout.Infinite, cancellationToken);
    }
}

internal sealed class LambdaHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(answer(request));
}
