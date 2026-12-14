// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.TrackerSync.Tests;

public class ProgressTests
{
    private static readonly MappingTarget Whole = MappingTarget.Identity(500);

    [Fact]
    public void InOrder_IsTheLastWatched()
        => Assert.Equal(3, SyncRules.ComputeProgress(Whole, [1, 2, 3]));

    [Fact]
    public void Gap_StopsTheRun()
        => Assert.Equal(2, SyncRules.ComputeProgress(Whole, [1, 2, 4, 5]));

    [Fact]
    public void FirstEpisodeUnwatched_IsZero()
        => Assert.Equal(0, SyncRules.ComputeProgress(Whole, [2, 3]));

    [Fact]
    public void Nothing_IsZero()
        => Assert.Equal(0, SyncRules.ComputeProgress(Whole, []));

    [Fact]
    public void Offset_MapsToTheAnilistNumber()
        // AniDB 1-40 are AniList 2-41.
        => Assert.Equal(4, SyncRules.ComputeProgress(new MappingTarget(500, 1, 40, 2), [1, 2, 3]));

    [Fact]
    public void SecondCour_CountsFromItsOwnStart()
    {
        // AniDB 13- are the second AniList entry's 1-.
        var second = new MappingTarget(600, 13, null, 1);
        Assert.Equal(2, SyncRules.ComputeProgress(second, Enumerable.Range(1, 14)));
    }

    [Fact]
    public void FirstCour_StopsAtItsEnd()
        => Assert.Equal(12, SyncRules.ComputeProgress(new MappingTarget(500, 1, 12, 1), Enumerable.Range(1, 20)));
}

public class OffsetRunTests
{
    // Regular 1-12 are the entry's 1-12; special 1 is its 13.
    private static readonly MappingTarget Regular = new(500, 1, 12, 1);
    private static readonly MappingTarget Special = new(500, 1, 1, 13) { Scope = EpisodeScope.Special };
    private static readonly MappingTarget[] Both = [Regular, Special];

    private static TrackerMedia Media(ListStatus? status, int progress)
        => new(500, 13, status is null ? null : new TrackerEntry(status, progress, 0, FuzzyDate.None, FuzzyDate.None));

    private static EntryUpdate? Plan(TrackerMedia media, MappingTarget target, IEnumerable<int> watched, int trigger, int[] other, bool rewatch = false)
    {
        var snapshot = Make.Snapshot(1, watched, trigger, rewatch) with { Scope = target.Scope, WatchedOther = other };
        return SyncRules.Plan(media, target, snapshot with { Related = snapshot.RelatedTo(target, Both) }, rewatch);
    }

    [Fact]
    public void ASpecialAlone_NeverFillsInTheEpisodesBeforeIt()
    {
        var update = Plan(Media(null, 0), Special, [1], 1, []);
        Assert.Equal(ListStatus.Current, update!.Status);
        Assert.Null(update.Progress);
        Assert.Null(Plan(Media(ListStatus.Current, 5), Special, [1], 1, []));
    }

    [Fact]
    public void TheSpecialCounts_OnceTheEpisodesBeforeItDo()
    {
        // ...on the tracker.
        Assert.Equal((ListStatus.Completed, 13), (Plan(Media(ListStatus.Current, 12), Special, [1], 1, [])! is var u ? (u.Status, u.Progress) : default));
        // ...or in Shoko.
        Assert.Equal(13, Plan(Media(ListStatus.Current, 3), Special, [1], 1, [.. Enumerable.Range(1, 12)])!.Progress);
    }

    [Fact]
    public void TheSpecialWatchedFirst_IsTakenAlongByTheLastRegularEpisode()
    {
        var update = Plan(Media(ListStatus.Current, 11), Regular, Enumerable.Range(1, 12), 12, [1]);
        Assert.Equal((ListStatus.Completed, 13), (update!.Status, update.Progress));
        Assert.Equal(12, Plan(Media(ListStatus.Current, 11), Regular, Enumerable.Range(1, 12), 12, [])!.Progress);
    }

    [Fact]
    public void ASpecialAlone_IsNoRewatchOfTheWholeEntry()
    {
        Assert.Null(Plan(Media(ListStatus.Completed, 13), Special, [1], 1, [], rewatch: true));
        Assert.Null(Plan(Media(ListStatus.Repeating, 3), Special, [1], 1, [], rewatch: true));
    }

    [Fact]
    public void RegularRunsWithAGapBetween_StopAtTheGap()
    {
        MappingTarget first = new(500, 1, 12, 1), second = new(500, 14, null, 13);
        EntryUpdate? At(int[] watched)
        {
            var snapshot = Make.Snapshot(1, watched, watched[^1]);
            return SyncRules.Plan(new TrackerMedia(500, 24, null), second, snapshot with { Related = snapshot.RelatedTo(second, [first, second]) }, false);
        }

        Assert.Null(At([14])!.Progress);
        Assert.Equal(13, At([.. Enumerable.Range(1, 12), 14])!.Progress);
    }

    [Fact]
    public void RegularRunAfterAPrologue_IsTakenAsItIs()
    {
        // AniDB lists the entry's first episode as a special: 1-40 are 2-41.
        var regular = new MappingTarget(500, 1, 40, 2);
        var prologue = new MappingTarget(500, 1, 1, 1) { Scope = EpisodeScope.Special };
        var snapshot = Make.Snapshot(1, [1, 2], 2);
        Assert.Equal(3, SyncRules.Plan(new TrackerMedia(500, 41, null), regular, snapshot with { Related = snapshot.RelatedTo(regular, [regular, prologue]) }, false)!.Progress);
        Assert.Equal(3, SyncRules.Plan(new TrackerMedia(500, 41, null), regular, snapshot, false)!.Progress);
    }
}

public class StatusTests
{
    private static readonly MappingTarget Whole = MappingTarget.Identity(500);

    private static TrackerMedia Media(int? episodes, ListStatus? status = null, int progress = 0, int repeat = 0, bool entry = true)
        => new(500, episodes, entry ? new TrackerEntry(status, progress, repeat, FuzzyDate.None, FuzzyDate.None) : null);

    [Fact]
    public void NoEntry_FirstWatch_IsCurrent()
    {
        var update = SyncRules.Plan(Media(12, entry: false), Whole, Make.Snapshot(1, [1], 1), false);
        Assert.NotNull(update);
        Assert.Equal(ListStatus.Current, update.Status);
        Assert.Equal(1, update.Progress);
        Assert.NotNull(update.StartedAt);
        Assert.Null(update.CompletedAt);
    }

    [Fact]
    public void NoEntry_WatchedOutOfOrder_IsCurrentWithoutProgress()
    {
        var update = SyncRules.Plan(Media(12, entry: false), Whole, Make.Snapshot(1, [3], 3), false);
        Assert.NotNull(update);
        Assert.Equal(ListStatus.Current, update.Status);
        Assert.Null(update.Progress);
    }

    [Fact]
    public void Planning_FirstWatch_IsCurrent()
    {
        var update = SyncRules.Plan(Media(12, ListStatus.Planning), Whole, Make.Snapshot(1, [1], 1), false);
        Assert.Equal(ListStatus.Current, update!.Status);
        Assert.Equal(1, update.Progress);
    }

    [Fact]
    public void Current_Progress_StaysCurrent()
    {
        var update = SyncRules.Plan(Media(12, ListStatus.Current, 3), Whole, Make.Snapshot(1, [1, 2, 3, 4], 4), false);
        Assert.Null(update!.Status);
        Assert.Equal(4, update.Progress);
    }

    [Fact]
    public void LastEpisode_IsCompleted()
    {
        var update = SyncRules.Plan(Media(12, ListStatus.Current, 11), Whole, Make.Snapshot(1, Enumerable.Range(1, 12), 12), false);
        Assert.Equal(ListStatus.Completed, update!.Status);
        Assert.Equal(12, update.Progress);
        Assert.NotNull(update.CompletedAt);
    }

    [Fact]
    public void NoEntry_WholeSeriesAtOnce_IsCompleted()
    {
        var update = SyncRules.Plan(Media(3, entry: false), Whole, Make.Snapshot(1, [1, 2, 3], 3), false);
        Assert.Equal(ListStatus.Completed, update!.Status);
        Assert.Equal(3, update.Progress);
    }

    [Fact]
    public void StillAiring_NeverCompletes_EvenAtTheKnownCount()
    {
        var media = new TrackerMedia(500, 12, new TrackerEntry(ListStatus.Current, 11, 0, FuzzyDate.None, FuzzyDate.None), Airing: true);
        var update = SyncRules.Plan(media, Whole, Make.Snapshot(1, Enumerable.Range(1, 12), 12), false);
        Assert.Null(update!.Status);
        Assert.Equal(12, update.Progress);
        Assert.Null(update.CompletedAt);
    }

    [Fact]
    public void IdentityTarget_ProgressIsClampedToTheEpisodeCount()
    {
        // AniDB lists 13 episodes, the tracker 12.
        var update = SyncRules.Plan(Media(12, ListStatus.Current, 11), Whole, Make.Snapshot(1, Enumerable.Range(1, 13), 13), false);
        Assert.Equal(12, update!.Progress);
        Assert.Equal(ListStatus.Completed, update.Status);
        var atCount = SyncRules.Plan(Media(12, ListStatus.Current, 12), Whole, Make.Snapshot(1, Enumerable.Range(1, 13), 13), false);
        Assert.Null(atCount!.Progress);
        Assert.Equal(ListStatus.Completed, atCount.Status);
    }

    [Fact]
    public void UnknownEpisodeCount_NeverCompletes()
    {
        var update = SyncRules.Plan(Media(null, ListStatus.Current, 99), Whole, Make.Snapshot(1, Enumerable.Range(1, 100), 100), false);
        Assert.Null(update!.Status);
        Assert.Equal(100, update.Progress);
    }

    [Fact]
    public void NeverLowersProgress()
        => Assert.Null(SyncRules.Plan(Media(24, ListStatus.Current, 10), Whole, Make.Snapshot(1, [1, 2, 3, 4, 5], 5), false));

    [Fact]
    public void MidSeriesStart_ContinuesFromTheTrackersProgress()
    {
        // At 5 on the tracker, only episode 6 watched in Shoko.
        var update = SyncRules.Plan(Media(24, ListStatus.Current, 5), Whole, Make.Snapshot(1, [6], 6), false);
        Assert.Equal(6, update!.Progress);

        var two = SyncRules.Plan(Media(24, ListStatus.Current, 5), Whole, Make.Snapshot(1, [6, 7], 7), false);
        Assert.Equal(7, two!.Progress);
    }

    [Fact]
    public void MidSeriesStart_AGapAfterTheTrackersProgress_SendsNothing()
        => Assert.Null(SyncRules.Plan(Media(24, ListStatus.Current, 5), Whole, Make.Snapshot(1, [7], 7), false));

    [Fact]
    public void SameProgress_SendsNothing()
        => Assert.Null(SyncRules.Plan(Media(24, ListStatus.Current, 5), Whole, Make.Snapshot(1, [1, 2, 3, 4, 5], 5), false));

    [Fact]
    public void Paused_ProgressUp_IsCurrent_WhenResumeIsOn()
    {
        var update = SyncRules.Plan(Media(24, ListStatus.Paused, 2), Whole, Make.Snapshot(1, [1, 2, 3], 3), new PlanOptions(ResumePausedDropped: true));
        Assert.Equal(ListStatus.Current, update!.Status);
        Assert.Equal(3, update.Progress);
    }

    [Theory]
    [InlineData(ListStatus.Paused)]
    [InlineData(ListStatus.Dropped)]
    public void PausedOrDropped_StatusIsLeftAlone_ByDefault(ListStatus parked)
    {
        var update = SyncRules.Plan(Media(24, parked, 2), Whole, Make.Snapshot(1, [1, 2, 3], 3), false);
        Assert.Null(update!.Status);
        Assert.Equal(3, update.Progress);
        // Not even finishing it changes the status.
        var finished = SyncRules.Plan(Media(3, parked, 2), Whole, Make.Snapshot(1, [1, 2, 3], 3), false);
        Assert.Null(finished!.Status);
        Assert.Null(finished.CompletedAt);
    }

    [Fact]
    public void Dropped_NoProgressUp_IsLeftAlone()
        => Assert.Null(SyncRules.Plan(Media(24, ListStatus.Dropped, 5), Whole, Make.Snapshot(1, [1, 2], 2), false));

    [Fact]
    public void Completed_IsLeftAlone()
        => Assert.Null(SyncRules.Plan(Media(12, ListStatus.Completed, 12), Whole, Make.Snapshot(1, [1], 1, repeat: true), false));

    [Fact]
    public void Rewatch_Episode1Again_IsRepeating()
    {
        var update = SyncRules.Plan(Media(12, ListStatus.Completed, 12, repeat: 0), Whole, Make.Snapshot(1, Enumerable.Range(1, 12), 1, repeat: true), true);
        Assert.Equal(ListStatus.Repeating, update!.Status);
        Assert.Equal(1, update.Progress);
    }

    [Fact]
    public void Rewatch_FirstTimeWatchOfEpisode1_DoesNotRepeat()
        => Assert.Null(SyncRules.Plan(Media(12, ListStatus.Completed, 12), Whole, Make.Snapshot(1, [1], 1, repeat: false), true));

    [Fact]
    public void Rewatch_Finish_IsCompletedWithRepeatRaised()
    {
        var update = SyncRules.Plan(Media(12, ListStatus.Repeating, 11, repeat: 1), Whole, Make.Snapshot(1, Enumerable.Range(1, 12), 12, repeat: true), true);
        Assert.Equal(ListStatus.Completed, update!.Status);
        Assert.Equal(12, update.Progress);
        Assert.Equal(2, update.Repeat);
    }

    [Fact]
    public void Rewatch_JumpAhead_SendsNothing_NeverCompletes()
    {
        // Rewatching at 3; episode 12 played again, 4-11 not rewatched.
        Assert.Null(SyncRules.Plan(Media(12, ListStatus.Repeating, 3, repeat: 1), Whole, Make.Snapshot(1, Enumerable.Range(1, 12), 12, repeat: true), true));
    }

    [Fact]
    public void Rewatch_TriggerNotWatched_SendsNothing()
        => Assert.Null(SyncRules.Plan(Media(12, ListStatus.Repeating, 11, repeat: 1), Whole, Make.Snapshot(1, Enumerable.Range(1, 11), 12, repeat: true), true));

    [Fact]
    public void Rewatch_AnEpisodeOfTheRunUnwatched_NeverCompletes()
    {
        var watched = Enumerable.Range(1, 12).Where(n => n != 5);
        Assert.Null(SyncRules.Plan(Media(12, ListStatus.Repeating, 11, repeat: 1), Whole, Make.Snapshot(1, watched, 12, repeat: true), true));
    }

    [Fact]
    public void Rewatch_NextEpisode_RaisesProgressByTheRun()
    {
        var update = SyncRules.Plan(Media(12, ListStatus.Repeating, 3, repeat: 1), Whole, Make.Snapshot(1, Enumerable.Range(1, 12), 4, repeat: true), true);
        Assert.Equal(4, update!.Progress);
        Assert.Null(update.Status);
        Assert.Null(update.Repeat);
    }

    [Fact]
    public void Rewatch_Off_LeavesRepeatingAlone()
        => Assert.Null(SyncRules.Plan(Media(12, ListStatus.Repeating, 3), Whole, Make.Snapshot(1, Enumerable.Range(1, 12), 4, repeat: true), false));
}

public class TargetTests
{
    [Fact]
    public void ShokoLink_WithoutMappingRanges_IsIdentity()
    {
        var targets = SyncRules.ResolveTargets([500], [], useShokoLinks: true);
        Assert.Equal([MappingTarget.Identity(500)], targets);
    }

    [Fact]
    public void ShokoLink_UsesTheMappingRangesForTheSameID()
    {
        var mapped = new[] { new MappingTarget(500, 1, 40, 2) };
        Assert.Equal(mapped, SyncRules.ResolveTargets([500], mapped, useShokoLinks: true));
    }

    [Fact]
    public void ShokoLink_WinsOverADifferentMapping()
    {
        var mapped = new[] { MappingTarget.Identity(999) };
        Assert.Equal([MappingTarget.Identity(500)], SyncRules.ResolveTargets([500], mapped, useShokoLinks: true));
    }

    [Fact]
    public void ShokoLink_TheFileDoesNotKnow_IsNotTakenForALaterSeason()
    {
        // The file has the first season; Shoko links the new one, which the file does not have yet.
        var mapped = new[] { new MappingTarget(1, 1, 12, 1) };
        Assert.DoesNotContain(SyncRules.ResolveTargets([2], mapped, useShokoLinks: true, triggerEpisode: 13), t => t.Contains(13));
        Assert.DoesNotContain(SyncRules.ResolveTargets([2], mapped, useShokoLinks: true), t => t.Contains(13));

        // Once the file has the new season, its range is used, whatever Shoko links.
        MappingTarget[] both = [.. mapped, new(2, 13, null, 1)];
        Assert.Equal([both[1]], SyncRules.ResolveTargets([2], both, useShokoLinks: true, triggerEpisode: 13));
        Assert.Equal([both[1]], SyncRules.ResolveTargets([3], both, useShokoLinks: true, triggerEpisode: 13).Where(t => t.Contains(13)));
        // The same with the first season missing from the file.
        Assert.Equal([both[1]], SyncRules.ResolveTargets([1], [both[1]], useShokoLinks: true, triggerEpisode: 13).Where(t => t.Contains(13)));
    }

    [Fact]
    public void ShokoLinksOff_UsesTheMapping()
    {
        var mapped = new[] { MappingTarget.Identity(999) };
        Assert.Equal(mapped, SyncRules.ResolveTargets([500], mapped, useShokoLinks: false));
    }

    [Fact]
    public void NoLinks_UsesTheMapping()
    {
        var mapped = new[] { new MappingTarget(1, 1, 12, 1), new MappingTarget(2, 13, null, 1) };
        Assert.Equal(mapped, SyncRules.ResolveTargets([], mapped, useShokoLinks: true));
    }

    [Fact]
    public void ShokoLinksFirstCourOnly_SecondCourComesFromTheMapping()
    {
        var mapped = new[] { new MappingTarget(1, 1, 12, 1), new MappingTarget(2, 13, null, 1) };
        var targets = SyncRules.ResolveTargets([1], mapped, useShokoLinks: true, triggerEpisode: 13);
        Assert.Contains(new MappingTarget(2, 13, null, 1), targets);
        // Inside the linked cour, only Shoko's link counts.
        Assert.Equal([new MappingTarget(1, 1, 12, 1)], SyncRules.ResolveTargets([1], mapped, useShokoLinks: true, triggerEpisode: 5));
    }

    [Fact]
    public void ShokoLinksTwo_MappingCoversOnlyOne_TheMappingFillsTheRest()
    {
        var mapped = new[] { new MappingTarget(1, 1, 12, 1), new MappingTarget(3, 13, null, 1) };
        var targets = SyncRules.ResolveTargets([1, 2], mapped, useShokoLinks: true, triggerEpisode: 13);
        Assert.Equal([new MappingTarget(3, 13, null, 1)], targets.Where(t => t.Contains(13)));
    }
}

public class ShokoLinkRuleTests
{
    private static readonly IReadOnlyList<int> Anilist = [176314];
    private static readonly IReadOnlyList<int> Mal = [58518];

    [Fact]
    public void Anilist_AlwaysGetsShokosLinks()
    {
        Assert.Equal(Anilist, SyncRules.ShokoLinksFor(TrackerIDs.Anilist, EpisodeScope.Regular, Anilist, Mal, [MappingTarget.Identity(1)], [1]));
        Assert.Equal(Anilist, SyncRules.ShokoLinksFor(TrackerIDs.Anilist, EpisodeScope.Regular, Anilist, Mal, [], [1]));
    }

    [Fact]
    public void Mal_UsesTheStoredMalID_OnlyWhenTheMappingFileHasNothing()
    {
        Assert.Equal(Mal, SyncRules.ShokoLinksFor(TrackerIDs.MyAnimeList, EpisodeScope.Regular, Anilist, Mal, [], [2]));
        // A mapping that covers the episode wins: the series syncs exactly as before.
        Assert.Empty(SyncRules.ShokoLinksFor(TrackerIDs.MyAnimeList, EpisodeScope.Regular, Anilist, Mal, [MappingTarget.Identity(5100)], [2]));
        // A mapping that stops short of the episode (an airing season mapped only so far) leaves the fallback.
        Assert.Equal(Mal, SyncRules.ShokoLinksFor(TrackerIDs.MyAnimeList, EpisodeScope.Regular, Anilist, Mal, [new MappingTarget(5100, 1, 4, 1)], [6]));
        // History: the fallback only when no watched episode is covered at all.
        Assert.Empty(SyncRules.ShokoLinksFor(TrackerIDs.MyAnimeList, EpisodeScope.Regular, Anilist, Mal, [new MappingTarget(5100, 1, 4, 1)], [3, 6]));
    }

    [Fact]
    public void Specials_NeverGetShokosLinks()
    {
        Assert.Empty(SyncRules.ShokoLinksFor(TrackerIDs.Anilist, EpisodeScope.Special, Anilist, Mal, [], [1]));
        Assert.Empty(SyncRules.ShokoLinksFor(TrackerIDs.MyAnimeList, EpisodeScope.Special, Anilist, Mal, [], [1]));
    }
}
