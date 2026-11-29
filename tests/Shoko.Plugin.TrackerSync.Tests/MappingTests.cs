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
    public void RatioAndNonContiguousTargets_AreSkipped()
        => Assert.Empty(Parsed.Get(50));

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
        => Assert.Equal(4, Parsed.Count);

    [Theory]
    [InlineData("1-12", "1-13")]
    [InlineData("1-", "1-12")]
    [InlineData("x", "1")]
    [InlineData("0", "1")]
    [InlineData("5-3", "5-3")]
    public void MismatchedOrBadRanges_DoNotParse(string source, string target)
        => Assert.False(AnimeMappings.TryParseRange(source, target, out _, out _, out _));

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

            var empty = new MappingStore(factory.Object, () => new TrackerSyncConfiguration(), Path.Combine(folder.FullName, "none.json"), TimeProvider.System, NullLogger.Instance);
            Assert.Empty(await empty.GetAsync(10, TestContext.Current.CancellationToken));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}

internal sealed class LambdaHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(answer(request));
}
