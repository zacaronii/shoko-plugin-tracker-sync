// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// What one Shoko user has watched of one series, taken when a sync runs.
/// </summary>
/// <param name="SeriesName">The series' name, for the log.</param>
/// <param name="AnidbAnimeID">The series' AniDB anime ID.</param>
/// <param name="LinkedMediaIDs">The tracker IDs Shoko links the series to (AniList links), best first; empty when there are none.</param>
/// <param name="Watched">The watched regular (AniDB type Episode) episode numbers and when each was last played.</param>
/// <param name="TriggerEpisodeNumber">The regular episode whose watch started the sync.</param>
/// <param name="TriggerIsRepeat">Whether that episode's watch was a rewatch: see <see cref="PluginStateStore.ObservePlay"/>.</param>
/// <param name="WatchedAt">When the triggering watch happened (UTC), compared with a tracker's "live since"; <c>null</c> when unknown.</param>
/// <param name="Scope">Whether the trigger (and <paramref name="Watched"/>) are regular episodes or specials.</param>
public sealed record SeriesSnapshot(
    string SeriesName,
    int AnidbAnimeID,
    IReadOnlyList<int> LinkedMediaIDs,
    IReadOnlyDictionary<int, DateTime?> Watched,
    int TriggerEpisodeNumber,
    bool TriggerIsRepeat,
    DateTimeOffset? WatchedAt = null,
    EpisodeScope Scope = EpisodeScope.Regular
)
{
    /// <summary>
    /// The episode numbers (of <see cref="Scope"/>) whose watch in this sync
    /// was a rewatch; the trigger is among them when
    /// <see cref="TriggerIsRepeat"/>.
    /// </summary>
    public IReadOnlySet<int> Rewatched { get; init; } = TriggerIsRepeat ? new HashSet<int> { TriggerEpisodeNumber } : new HashSet<int>();

    /// <summary>
    /// The episodes (of <see cref="Scope"/>) this sync is for, when more than
    /// the trigger were gathered, and when each was watched.
    /// </summary>
    public IReadOnlyDictionary<int, DateTimeOffset?>? Gathered { get; init; }

    /// <summary>The episodes this sync is for and when each was watched: the gathered ones, else the trigger alone.</summary>
    public IReadOnlyDictionary<int, DateTimeOffset?> Episodes => Gathered ?? new Dictionary<int, DateTimeOffset?> { [TriggerEpisodeNumber] = WatchedAt };

    /// <summary>
    /// This snapshot for some of its <see cref="Episodes"/>; the last
    /// watched of them is the trigger.
    /// </summary>
    public SeriesSnapshot For(IReadOnlyCollection<int> episodes)
    {
        var gathered = episodes.ToDictionary(e => e, e => Episodes[e]);
        var trigger = episodes.OrderBy(e => gathered[e] ?? DateTimeOffset.MinValue).ThenBy(e => e).Last();
        return this with { TriggerEpisodeNumber = trigger, TriggerIsRepeat = Rewatched.Contains(trigger), WatchedAt = gathered[trigger], Gathered = gathered };
    }

    /// <summary>
    /// The MyAnimeList IDs on the AniList entries Shoko links the series to
    /// (the cross-source IDs Shoko stores with its AniList data), best first;
    /// empty when there are none.
    /// </summary>
    public IReadOnlyList<int> LinkedMalIDs { get; init; } = [];

    /// <summary>
    /// The watched episode numbers of the other scope (the specials when
    /// <see cref="Scope"/> is regular, and the other way round), for an
    /// entry the mapping file fills from both.
    /// </summary>
    public IReadOnlyCollection<int> WatchedOther { get; init; } = [];

    /// <summary>
    /// The other runs of this series on the same tracker entry, with what is
    /// watched of each; set for the target being planned.
    /// </summary>
    public IReadOnlyList<RelatedRun> Related { get; init; } = [];

    /// <summary>
    /// The runs among <paramref name="mapped"/> that share an entry with
    /// <paramref name="target"/>, for <see cref="Related"/>.
    /// </summary>
    /// <param name="target">The target being planned.</param>
    /// <param name="mapped">The mapping file's targets for the series, of both scopes.</param>
    public IReadOnlyList<RelatedRun> RelatedTo(MappingTarget target, IEnumerable<MappingTarget> mapped)
        => [.. mapped
            .Where(t => t.MediaID == target.MediaID && t != target)
            .Select(t => new RelatedRun(t, t.Scope == Scope ? [.. Watched.Keys] : WatchedOther))];

    /// <summary>
    /// Shoko's watched state of the series in this scope, as text: changes
    /// whenever an episode is watched or unwatched.
    /// </summary>
    public string WatchedState => $"{(Scope is EpisodeScope.Special ? "S" : "R")}:{string.Join(",", Watched.Keys.Order())}";
}

/// <summary>
/// Another run of the same series on the same tracker entry.
/// </summary>
/// <param name="Target">The run.</param>
/// <param name="Watched">The watched episode numbers of its scope.</param>
public sealed record RelatedRun(MappingTarget Target, IReadOnlyCollection<int> Watched);

/// <summary>
/// The rules that turn what was watched in Shoko into a tracker update (AniList terms).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Progress is the run of watched regular episodes from the first one
/// without a gap: watching 1, 2 and 4 is progress 2. Specials count only
/// where the mapping file puts them on an entry, and then in their place.</item>
/// <item>Progress is never lowered and scores are never sent.</item>
/// <item>No entry or PLANNING becomes CURRENT on the first watch; PAUSED or
/// DROPPED becomes CURRENT when progress goes up; reaching the last episode
/// (AniList's episode count) is COMPLETED.</item>
/// <item>A COMPLETED entry is left alone, unless rewatches are synced:
/// watching episode 1 again sets REPEATING, and finishing sets COMPLETED with
/// the rewatch count raised by one.</item>
/// <item>A start date is filled in only when the entry has none; the same for
/// the completion date.</item>
/// </list>
/// </remarks>
public static class SyncRules
{
    /// <summary>
    /// The tracker IDs Shoko links a series to, for one tracker: for AniList,
    /// Shoko's AniList links (used before the mapping file); for MyAnimeList,
    /// the MAL IDs on those AniList entries, but only as a fallback, when the
    /// mapping file has no target covering any of <paramref name="episodes"/>,
    /// so a series the mapping file handles syncs exactly as before. Shoko
    /// links the series (its regular episodes), never a special on its own.
    /// </summary>
    /// <param name="trackerID">The tracker (<see cref="TrackerIDs"/>).</param>
    /// <param name="scope">Regular episodes or specials.</param>
    /// <param name="anilistIDs">Shoko's AniList links for the series.</param>
    /// <param name="malIDs">The MAL IDs on those AniList entries.</param>
    /// <param name="mapped">The mapping file's targets for the series.</param>
    /// <param name="episodes">The episodes being synced.</param>
    public static IReadOnlyList<int> ShokoLinksFor(string trackerID, EpisodeScope scope, IReadOnlyList<int> anilistIDs, IReadOnlyList<int> malIDs, IReadOnlyList<MappingTarget> mapped, IEnumerable<int> episodes)
    {
        if (scope is not EpisodeScope.Regular)
            return [];
        if (trackerID == TrackerIDs.Anilist)
            return anilistIDs;
        if (trackerID == TrackerIDs.MyAnimeList && !episodes.Any(e => mapped.Any(t => t.Contains(e))))
            return malIDs;
        return [];
    }

    /// <summary>
    /// The AniList targets for a series: Shoko's own AniList links first
    /// (refined by the mapping file's episode ranges when it has them), else
    /// the mapping file's targets. When the trigger episode is given and none
    /// of Shoko's linked targets covers it (Shoko links only the first cour,
    /// say), the mapping file's targets that cover it are merged in. A linked
    /// entry the mapping file does not know stands in for the file's first
    /// entry of the series only: an episode past that is never taken for an
    /// episode of the linked entry.
    /// </summary>
    /// <param name="linkedMediaIDs">Shoko's AniList links for the series.</param>
    /// <param name="mapped">The mapping file's targets for the series' AniDB anime.</param>
    /// <param name="useShokoLinks">Whether Shoko's links are used.</param>
    /// <param name="triggerEpisode">The episode whose watch started the sync, when known.</param>
    public static IReadOnlyList<MappingTarget> ResolveTargets(IReadOnlyList<int> linkedMediaIDs, IReadOnlyList<MappingTarget> mapped, bool useShokoLinks, int? triggerEpisode = null)
    {
        if (useShokoLinks && linkedMediaIDs.Count > 0)
        {
            var result = new List<MappingTarget>();
            foreach (var id in linkedMediaIDs.Distinct())
            {
                var ranges = mapped.Where(t => t.MediaID == id).ToList();
                if (ranges.Count > 0)
                    result.AddRange(ranges);
                else if (linkedMediaIDs.Distinct().Count() is 1)
                    result.Add(Unmapped(id, mapped));
            }

            if (result.Count > 0)
            {
                if (triggerEpisode is { } episode && !result.Any(t => t.Contains(episode)))
                    result.AddRange(mapped.Where(t => t.Contains(episode) && !result.Contains(t)));
                return result;
            }
        }

        return mapped;
    }

    // Taken episode for episode, up to where the file's first entry ends (or, when the file starts further on, begins).
    private static MappingTarget Unmapped(int id, IReadOnlyList<MappingTarget> mapped)
    {
        if (mapped.MinBy(t => t.SourceStart) is not { } first)
            return MappingTarget.Identity(id);
        if (first.SourceStart > 1)
            return MappingTarget.Identity(id) with { SourceEnd = first.SourceStart - 1 };
        var ends = mapped.Where(t => t.MediaID == first.MediaID).Select(t => t.SourceEnd).ToList();
        return MappingTarget.Identity(id) with { SourceEnd = ends.Contains(null) ? null : ends.Max() };
    }

    /// <summary>
    /// The AniList progress for a target: the AniList episode number of the
    /// last episode in the gap-free run of watched episodes that starts at the
    /// target's first episode; 0 when its first episode is not watched.
    /// </summary>
    public static int ComputeProgress(MappingTarget target, IEnumerable<int> watchedEpisodeNumbers)
        => ComputeProgress(target, watchedEpisodeNumbers, 0);

    /// <summary>
    /// The progress for a target, where the tracker already counts
    /// <paramref name="trackerProgress"/> episodes: the source episodes those
    /// cover count as watched, so a run can go on from the tracker's
    /// progress (a user at 5 on the tracker who watches 6 in Shoko gets 6)
    /// even when Shoko does not have the earlier episodes as watched.
    /// </summary>
    public static int ComputeProgress(MappingTarget target, IEnumerable<int> watchedEpisodeNumbers, int trackerProgress)
    {
        if (trackerProgress > 0)
        {
            var counted = new HashSet<int>(watchedEpisodeNumbers);
            for (var number = target.SourceStart; target.ProgressAt(number) is { } at && at <= trackerProgress; number++)
                counted.Add(number);
            watchedEpisodeNumbers = counted;
        }

        var watched = watchedEpisodeNumbers as ISet<int> ?? watchedEpisodeNumbers.ToHashSet();
        var run = 0;
        while (target.Contains(target.SourceStart + run) && watched.Contains(target.SourceStart + run))
            run++;
        return target.ProgressThrough(run) ?? 0;
    }

    /// <summary>
    /// The progress for an entry, over every run of the series mapped to it:
    /// a run that starts further on counts only once the episodes before it
    /// are counted (see <see cref="SkipsAhead"/>), and a run already watched
    /// is taken along when the progress reaches it.
    /// </summary>
    internal static int ComputeProgress(MappingTarget target, SeriesSnapshot snapshot, int trackerProgress)
    {
        var runs = snapshot.Related.Prepend(new RelatedRun(target, [.. snapshot.Watched.Keys])).ToList();
        var reached = trackerProgress;
        for (var raised = true; raised;)
        {
            raised = false;
            foreach (var run in runs)
            {
                if (SkipsAhead(run.Target, runs.Select(r => r.Target), reached) || ComputeProgress(run.Target, run.Watched, reached) is var progress && progress <= reached)
                    continue;
                reached = progress;
                raised = true;
            }
        }

        return reached;
    }

    /// <summary>
    /// Whether counting a run would skip episodes of the entry nobody is
    /// known to have watched: the run starts after the next episode, and it
    /// is a special (mapped to, say, episode 13 of 13), or the episodes
    /// before it are regular episodes of the same series. A regular run that
    /// starts further on with nothing of the kind before it (the entry counts
    /// a prologue AniDB lists as a special, or an earlier AniDB anime) is
    /// taken as it is.
    /// </summary>
    internal static bool SkipsAhead(MappingTarget target, IEnumerable<MappingTarget> runs, int reached)
        => target.TargetStart > reached + 1
            && (target.Scope is EpisodeScope.Special
                || runs.Any(r => r.Scope is EpisodeScope.Regular && r.TargetStart < target.TargetStart && (r.SourceEnd is not { } end || r.ProgressAt(end) > reached)));

    /// <summary>
    /// The update to send for one target, or <c>null</c> when AniList is
    /// already up to date or should be left alone.
    /// </summary>
    /// <param name="media">The AniList anime and the user's entry.</param>
    /// <param name="target">The target the watch falls in.</param>
    /// <param name="snapshot">What was watched.</param>
    /// <param name="syncRewatches">Whether rewatches are synced.</param>
    public static EntryUpdate? Plan(TrackerMedia media, MappingTarget target, SeriesSnapshot snapshot, bool syncRewatches)
        => Plan(media, target, snapshot, new PlanOptions(SyncRewatches: syncRewatches));

    /// <summary>
    /// The update to send for one target, or <c>null</c> when the tracker is
    /// already up to date or should be left alone.
    /// </summary>
    /// <param name="media">The tracker's anime and the user's entry.</param>
    /// <param name="target">The target the watch falls in.</param>
    /// <param name="snapshot">What was watched.</param>
    /// <param name="options">The user's choices.</param>
    public static EntryUpdate? Plan(TrackerMedia media, MappingTarget target, SeriesSnapshot snapshot, PlanOptions options)
    {
        var syncRewatches = options.SyncRewatches;
        var inTarget = snapshot.Watched.Where(w => target.Contains(w.Key)).ToList();
        var total = media.Episodes is > 0 ? media.Episodes : null;
        // Never past the tracker's episode count (an identity target is open-ended).
        int Clamp(int value) => total is { } t && value > t ? t : value;
        var progress = Clamp(ComputeProgress(target, snapshot, media.Entry is { Status: not (ListStatus.Completed or ListStatus.Repeating) } counted ? counted.Progress : 0));
        bool SkipsTo(int reached) => SkipsAhead(target, snapshot.Related.Select(r => r.Target), reached);
        var triggerWatched = snapshot.Watched.ContainsKey(snapshot.TriggerEpisodeNumber);
        var firstWatched = Earliest(inTarget.Select(w => w.Value));
        var lastWatched = Latest(inTarget.Select(w => w.Value));
        // Completed only once the anime has finished airing, even when progress reaches the known count.
        bool Completes(int value) => total is { } t && value >= t && !media.Airing;

        var entry = media.Entry;
        if (entry is null)
        {
            if (inTarget.Count is 0)
                return null;
            var status = Completes(progress) ? ListStatus.Completed : ListStatus.Current;
            return new EntryUpdate(
                media.ID,
                Status: status,
                Progress: progress > 0 ? progress : null,
                StartedAt: Date(firstWatched),
                CompletedAt: status is ListStatus.Completed ? Date(lastWatched) : null,
                Private: options.MakeNewEntriesPrivate ? true : null
            );
        }

        switch (entry.Status)
        {
            case ListStatus.Completed:
            {
                // A rewatch starts with a real rewatch of the target's first episode.
                if (!syncRewatches || !snapshot.Rewatched.Contains(target.SourceStart) || !snapshot.Watched.ContainsKey(target.SourceStart) || SkipsTo(0))
                    return null;
                var rewatch = Clamp(RewatchProgress(target, snapshot, 0));
                // Finished again at once (a one-episode anime, or the whole run rewatched in one batch).
                if (Completes(rewatch) && AllWatched(target, snapshot, total!.Value))
                    return new EntryUpdate(media.ID, Repeat: entry.Repeat + 1);
                return new EntryUpdate(media.ID, Status: ListStatus.Repeating, Progress: rewatch);
            }

            case ListStatus.Repeating:
            {
                if (!syncRewatches || !triggerWatched || SkipsTo(entry.Progress))
                    return null;
                var rewatch = Clamp(RewatchProgress(target, snapshot, entry.Progress));
                if (rewatch <= entry.Progress)
                    return null;
                // Completed again only when every episode of the run is really watched.
                if (Completes(rewatch) && AllWatched(target, snapshot, total!.Value))
                    return new EntryUpdate(media.ID, Status: ListStatus.Completed, Progress: total, Repeat: entry.Repeat + 1);
                if (Completes(rewatch))
                    return null;
                return new EntryUpdate(media.ID, Progress: rewatch);
            }

            default:
            {
                var raised = progress > entry.Progress;
                var parked = entry.Status is ListStatus.Paused or ListStatus.Dropped;
                ListStatus? status = null;
                if (parked && !options.ResumePausedDropped)
                    status = null; // Left alone: only progress goes up.
                else if (Completes(progress))
                    status = ListStatus.Completed;
                else if (entry.Status is null or ListStatus.Planning && inTarget.Count > 0)
                    status = ListStatus.Current;
                else if (parked && raised)
                    status = ListStatus.Current;

                if (status == entry.Status)
                    status = null;
                if (status is null && !raised)
                    return null;

                var newStatus = status ?? entry.Status;
                return new EntryUpdate(
                    media.ID,
                    Status: status,
                    Progress: raised ? progress : null,
                    StartedAt: newStatus is ListStatus.Current or ListStatus.Completed && entry.StartedAt.IsEmpty ? Date(firstWatched) : null,
                    CompletedAt: newStatus is ListStatus.Completed && entry.CompletedAt.IsEmpty ? Date(lastWatched) : null
                );
            }
        }
    }

    /// <summary>
    /// The progress of a rewatch: the gap-free run from the target's first
    /// episode over the episodes rewatched in this sync and those the
    /// tracker's rewatch progress already counts, where each must also be
    /// watched in Shoko.
    /// </summary>
    internal static int RewatchProgress(MappingTarget target, SeriesSnapshot snapshot, int trackerProgress)
    {
        var counted = new HashSet<int>(snapshot.Rewatched.Where(snapshot.Watched.ContainsKey));
        for (var number = target.SourceStart; target.ProgressAt(number) is { } at && at <= trackerProgress; number++)
        {
            if (snapshot.Watched.ContainsKey(number))
                counted.Add(number);
        }

        var run = 0;
        while (target.Contains(target.SourceStart + run) && counted.Contains(target.SourceStart + run))
            run++;
        return target.ProgressThrough(run) ?? 0;
    }

    // Whether every source episode up to the tracker's last episode is watched in Shoko.
    private static bool AllWatched(MappingTarget target, SeriesSnapshot snapshot, int total)
    {
        for (var number = target.SourceStart; target.ProgressAt(number) is { } at; number++)
        {
            if (!snapshot.Watched.ContainsKey(number))
                return false;
            if (at >= total)
                return true;
        }

        return false;
    }

    private static FuzzyDate? Date(DateTime? value) => value is { } date ? FuzzyDate.From(date) : null;

    private static DateTime? Earliest(IEnumerable<DateTime?> values)
        => values.Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty().Min() is var min && min != default ? min : null;

    private static DateTime? Latest(IEnumerable<DateTime?> values)
        => values.Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty().Max() is var max && max != default ? max : null;
}

/// <summary>
/// The one check every update passes before it is sent (or logged in a dry
/// run), whatever rule made it: nothing is ever lowered or overwritten. The
/// undo of a sent change is the only path around it.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Progress never goes down, except to start a rewatch (COMPLETED to
/// REPEATING starts over), and never past a known episode count.</item>
/// <item>The rewatch count never goes down.</item>
/// <item>Status only moves forward: planning to watching or completed;
/// watching, paused or dropped to watching or completed (paused/dropped
/// moves are the rules' to allow); completed to rewatching; rewatching to
/// completed. Completed is never set while the anime is still airing.</item>
/// <item>A date the entry already has is never replaced, and never cleared.</item>
/// </list>
/// </remarks>
public static class EntryGuard
{
    /// <summary>
    /// The update with every field that would lower or overwrite something
    /// taken out; <c>null</c> when nothing is left to send.
    /// </summary>
    public static EntryUpdate? Apply(TrackerMedia media, EntryUpdate update)
    {
        var entry = media.Entry;
        var total = media.Episodes is > 0 ? media.Episodes : null;

        var status = update.Status;
        // Still airing: not completed. A new entry is added as watching instead.
        var notCompleted = status is ListStatus.Completed && media.Airing;
        if (notCompleted)
            status = entry is null ? ListStatus.Current : null;
        if (status is { } to && !StatusMayMove(entry?.Status, entry is null, to))
            status = null;
        // A new entry never goes out without a status of its own (a tracker would pick a default).
        if (entry is null && status is null)
            return null;

        var progress = update.Progress;
        if (progress is { } p)
        {
            if (total is { } t && p > t)
                p = t;
            var restart = entry?.Status is ListStatus.Completed && status is ListStatus.Repeating;
            progress = p < 0 || entry is not null && p < entry.Progress && !restart ? null : p;
            if (entry is not null && progress == entry.Progress && !restart)
                progress = null;
        }

        // Private is only for an entry this update creates; an existing entry's flag is never touched.
        var isPrivate = entry is null && update.Private is true ? update.Private : null;
        var repeat = update.Repeat is { } r && (entry is null ? r >= 0 : r > entry.Repeat) ? update.Repeat : null;
        var started = update.StartedAt is { IsEmpty: false } && (entry is null || entry.StartedAt.IsEmpty) ? update.StartedAt : null;
        var completed = !notCompleted && update.CompletedAt is { IsEmpty: false } && (entry is null || entry.CompletedAt.IsEmpty) ? update.CompletedAt : null;

        // An existing entry needs something to change.
        if (status is null && progress is null && repeat is null && started is null && completed is null)
            return null;
        return update with { Status = status, Progress = progress, Repeat = repeat, StartedAt = started, CompletedAt = completed, Private = isPrivate };
    }

    private static bool StatusMayMove(ListStatus? from, bool newEntry, ListStatus to)
    {
        if (newEntry)
            return to is ListStatus.Current or ListStatus.Completed;
        return (from, to) switch
        {
            (ListStatus.Planning, ListStatus.Current or ListStatus.Completed) => true,
            (ListStatus.Current, ListStatus.Completed) => true,
            (ListStatus.Paused or ListStatus.Dropped, ListStatus.Current or ListStatus.Completed) => true,
            (ListStatus.Completed, ListStatus.Repeating) => true,
            (ListStatus.Repeating, ListStatus.Completed) => true,
            _ => false,
        };
    }
}
