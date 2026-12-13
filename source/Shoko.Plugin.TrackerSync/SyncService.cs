// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// What a sync did for one tracker target.
/// </summary>
public enum SyncOutcome
{
    /// <summary>The user has no active settings (disabled or no token); nothing was asked.</summary>
    Inactive,
    /// <summary>No tracker entry could be found for the series or the episode.</summary>
    NoTarget,
    /// <summary>The tracker has no anime with the mapped ID.</summary>
    NotOnTracker,
    /// <summary>The tracker is up to date, or the entry is left alone.</summary>
    UpToDate,
    /// <summary>Dry run: the update was logged, not sent.</summary>
    DryRun,
    /// <summary>The update was sent.</summary>
    Sent,
    /// <summary>The watch is from before live sync was turned on for the tracker; nothing was sent.</summary>
    BeforeLive,
    /// <summary>An undo was sent: the entry was deleted or put back.</summary>
    Undone,
    /// <summary>An undo was not sent: the entry was changed on the tracker since.</summary>
    LeftAlone,
    /// <summary>The user excluded the series; nothing was asked.</summary>
    Excluded,
}

/// <summary>
/// A change the plugin sent (or, in a dry run, would have sent) to one
/// tracker entry, with what the entry was before, so an unwatch can undo it.
/// </summary>
/// <param name="MediaID">The tracker's anime ID.</param>
/// <param name="Prior">The entry before the change; <c>null</c> when the change created it.</param>
/// <param name="After">The entry as the change left it.</param>
/// <param name="Episodes">The regular (AniDB) episode numbers whose watch the change carried: the trigger and every episode its progress step covered.</param>
/// <param name="DryRun">Whether it was only logged.</param>
public sealed record SentChange(int MediaID, TrackerEntry? Prior, TrackerEntry After, IReadOnlySet<int> Episodes, bool DryRun)
{
    /// <summary>The runs of the series on the entry, the one the change was planned for first: what an undo counts the episodes still watched with.</summary>
    public IReadOnlyList<MappingTarget> Runs { get; init; } = [];
}

/// <summary>
/// What a sync did for one target, with the change it made.
/// </summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Change">The change sent or logged, for <see cref="SyncOutcome.Sent"/> and <see cref="SyncOutcome.DryRun"/>.</param>
public sealed record SyncResult(SyncOutcome Outcome, SentChange? Change = null)
{
    /// <summary>The episode it is listed under: the last watched of those it is about.</summary>
    public int Episode { get; init; }

    /// <summary>The episodes (of the snapshot's scope) that are done with this result: no other target of theirs is still to come.</summary>
    public IReadOnlyCollection<int> Finished { get; init; } = [];
}

/// <summary>
/// What a sync asks and tells the one that remembers what was sent before.
/// </summary>
/// <param name="Undone">Says, for a tracker anime ID, the progress of a change to it the plugin undid while Shoko's watched state has not changed since; such an entry is left alone.</param>
/// <param name="CountedRewatch">Says, for a tracker anime ID and when the rewatch of its first episode was watched, the rewatch count already sent for that rewatch.</param>
/// <param name="CountRewatch">Told the same, with the count about to be sent.</param>
/// <param name="Done">Told each result as soon as there is one, so it is not lost when a later target fails.</param>
public sealed record SyncMemory(
    Func<int, int?>? Undone = null,
    Func<int, DateTimeOffset, int?>? CountedRewatch = null,
    Action<int, DateTimeOffset, int>? CountRewatch = null,
    Action<SyncResult>? Done = null
);

/// <summary>
/// Syncs one user's watch state of one series to one tracker.
/// </summary>
public sealed class SyncService
{
    private readonly ITrackerService _client;

    private readonly IMappingSource _mappings;

    private readonly Func<TrackerSyncConfiguration> _config;

    private readonly ILogger _logger;

    /// <summary>
    /// Creates the service.
    /// </summary>
    public SyncService(ITrackerService client, IMappingSource mappings, Func<TrackerSyncConfiguration> config, ILogger logger)
    {
        _client = client;
        _mappings = mappings;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Plans the update for a target; <see cref="SyncRules.Plan(TrackerMedia, MappingTarget, SeriesSnapshot, PlanOptions)"/> unless a test swaps it.
    /// </summary>
    internal Func<TrackerMedia, MappingTarget, SeriesSnapshot, PlanOptions, EntryUpdate?> Planner { get; init; } = SyncRules.Plan;

    /// <summary>
    /// The tracker this service syncs to.
    /// </summary>
    public ITrackerService Tracker => _client;

    /// <summary>
    /// Works out and sends (or, in a dry run, logs) the tracker update for
    /// the target the triggering episode falls in, with a user's AniList
    /// settings.
    /// </summary>
    /// <param name="settings">The user's settings.</param>
    /// <param name="username">The Shoko username, for the log.</param>
    /// <param name="snapshot">What the user has watched of the series.</param>
    /// <param name="cancellationToken">Stops the sync.</param>
    /// <exception cref="TrackerException">A tracker request failed.</exception>
    public Task<IReadOnlyList<SyncOutcome>> SyncAsync(AnilistUserSettings? settings, string username, SeriesSnapshot snapshot, CancellationToken cancellationToken)
        => SyncAccountAsync(settings is { IsActive: true } ? settings.ToAnilistAccount(settings.LiveSince) : null, username, snapshot, cancellationToken);

    /// <summary>
    /// Works out and sends (or, in a dry run, logs) the tracker update for
    /// the target the triggering episode falls in.
    /// </summary>
    /// <param name="account">The user's account on this tracker; <c>null</c> when they have none active.</param>
    /// <param name="username">The Shoko username, for the log.</param>
    /// <param name="snapshot">What the user has watched of the series.</param>
    /// <param name="cancellationToken">Stops the sync.</param>
    /// <exception cref="TrackerException">A tracker request failed.</exception>
    public async Task<IReadOnlyList<SyncOutcome>> SyncAccountAsync(TrackerAccount? account, string username, SeriesSnapshot snapshot, CancellationToken cancellationToken)
        => [.. (await SyncDetailedAsync(account, username, snapshot, cancellationToken).ConfigureAwait(false)).Select(r => r.Outcome)];

    /// <summary>
    /// Works out and sends (or, in a dry run, logs) the tracker update for
    /// every target one of the snapshot's episodes falls in, and says what
    /// changed. A target the tracker refuses for good does not stop the
    /// others; its error is thrown at the end.
    /// </summary>
    /// <param name="account">The user's account on this tracker; <c>null</c> when they have none active.</param>
    /// <param name="username">The Shoko username, for the log.</param>
    /// <param name="snapshot">What the user has watched of the series.</param>
    /// <param name="cancellationToken">Stops the sync.</param>
    /// <exception cref="TrackerException">A tracker request failed.</exception>
    /// <param name="memory">What was sent before; <c>null</c> for nothing.</param>
    public async Task<IReadOnlyList<SyncResult>> SyncDetailedAsync(TrackerAccount? account, string username, SeriesSnapshot snapshot, CancellationToken cancellationToken, SyncMemory? memory = null)
    {
        var results = new List<SyncResult>();
        void Add(SyncResult result)
        {
            results.Add(result);
            memory?.Done?.Invoke(result);
        }

        IReadOnlyList<SyncResult> All(SyncOutcome outcome)
        {
            Add(new(outcome) { Episode = snapshot.TriggerEpisodeNumber, Finished = [.. snapshot.Episodes.Keys] });
            return results;
        }

        if (account is null || string.IsNullOrWhiteSpace(account.Token))
            return All(SyncOutcome.Inactive);

        if (account.Excluded.Contains(snapshot.AnidbAnimeID))
        {
            _logger.LogInformation("Skipped {Tracker} for {User}: {Series} (AniDB {AnidbID}) is on their never-sync list.", _client.Name, username, snapshot.SeriesName, snapshot.AnidbAnimeID);
            return All(SyncOutcome.Excluded);
        }

        // Going live never sends the past: a watch (or a queued or retried one)
        // from before live sync was turned on stays a dry-run matter.
        if (!account.DryRun && account.LiveSince is { } liveSince)
        {
            var live = snapshot.Episodes.Where(e => !(e.Value < liveSince)).Select(e => e.Key).ToList();
            if (live.Count < snapshot.Episodes.Count)
            {
                var before = snapshot.For([.. snapshot.Episodes.Keys.Except(live)]);
                _logger.LogInformation("Skipped {Tracker} for {User}: {Series} (AniDB {AnidbID}) episode {Episode} is from before live sync was turned on (watched {WatchedAt:u}, live since {LiveSince:u}).", _client.Name, username, snapshot.SeriesName, snapshot.AnidbAnimeID, string.Join(", ", before.Episodes.Keys.Order()), before.WatchedAt, liveSince);
                if (live.Count is 0)
                    return All(SyncOutcome.BeforeLive);
                snapshot = snapshot.For(live);
            }
        }

        var config = _config();
        var mapped = await _mappings.GetAsync(snapshot.AnidbAnimeID, _client.ID, snapshot.Scope, cancellationToken).ConfigureAwait(false);
        var other = await _mappings.GetAsync(snapshot.AnidbAnimeID, _client.ID, snapshot.Scope is EpisodeScope.Special ? EpisodeScope.Regular : EpisodeScope.Special, cancellationToken).ConfigureAwait(false);
        var episodesByTarget = new Dictionary<MappingTarget, List<int>>();
        var missed = new List<int>();
        var fromShoko = new List<int>();
        foreach (var episode in snapshot.Episodes.Keys.Order())
        {
            // Shoko's links come from the AniList metadata plugin: AniList entries, and for MAL the
            // MAL IDs stored on them (a fallback only, when the mapping file has nothing for the episode).
            var linked = SyncRules.ShokoLinksFor(_client.ID, snapshot.Scope, snapshot.LinkedMediaIDs, snapshot.LinkedMalIDs, mapped, [episode]);
            if (_client.ID == TrackerIDs.MyAnimeList && linked.Count > 0 && config.UseShokoLinks)
                fromShoko.Add(episode);
            var found = SyncRules.ResolveTargets(linked, mapped, config.UseShokoLinks, episode).Where(t => t.Contains(episode)).ToList();
            if (found.Count is 0)
                missed.Add(episode);
            foreach (var target in found)
            {
                if (!episodesByTarget.TryGetValue(target, out var episodes))
                    episodesByTarget[target] = episodes = [];
                episodes.Add(episode);
            }
        }

        if (fromShoko.Count > 0)
            _logger.LogInformation("No mapping-file entry on {Tracker} for {Series} (AniDB {AnidbID}) episode {Episode}; using the MAL ID from Shoko's AniList data ({MalIDs}).", _client.Name, snapshot.SeriesName, snapshot.AnidbAnimeID, EpisodeLabel(snapshot.Scope, fromShoko), string.Join(", ", snapshot.LinkedMalIDs));
        if (missed.Count > 0)
        {
            _logger.LogInformation("No {Tracker} entry found for {Series} (AniDB {AnidbID}) episode {Episode}; nothing sent for {User}.", _client.Name, snapshot.SeriesName, snapshot.AnidbAnimeID, EpisodeLabel(snapshot.Scope, missed), username);
            Add(new(SyncOutcome.NoTarget) { Episode = snapshot.For(missed).TriggerEpisodeNumber, Finished = missed });
        }

        // In the order of the episodes, so an entry's first run is counted before the next one.
        var targets = episodesByTarget.OrderBy(t => t.Key.SourceStart).ToList();
        TrackerException? refused = null;
        for (var i = 0; i < targets.Count; i++)
        {
            var (target, episodes) = targets[i];
            var part = snapshot.For(episodes);
            SyncResult result;
            try
            {
                result = await SyncTargetAsync(account, username, part with { Related = part.RelatedTo(target, mapped.Concat(other)) }, target, cancellationToken, memory).ConfigureAwait(false);
            }
            catch (TrackerException ex) when (targets.Count > 1 && !ex.IsTransient && ex is not TrackerAuthException)
            {
                _logger.LogWarning("{Tracker} {MediaID} could not be updated for {User} ({Series}): {Message}", _client.Name, target.MediaID, username, snapshot.SeriesName, ex.Message);
                refused ??= ex;
                continue;
            }

            Add(result with { Episode = part.TriggerEpisodeNumber, Finished = [.. episodes.Where(e => !targets.Skip(i + 1).Any(t => t.Value.Contains(e)))] });
        }

        return refused is null ? results : throw refused;
    }

    private async Task<SyncResult> SyncTargetAsync(TrackerAccount account, string username, SeriesSnapshot snapshot, MappingTarget target, CancellationToken cancellationToken, SyncMemory? memory)
    {
        // An undone change is not sent again until Shoko's watched state changes.
        if (memory?.Undone?.Invoke(target.MediaID) is { } undoneProgress)
        {
            _logger.LogInformation("Skipped {Tracker} {MediaID} for {User}: the plugin undid its change (progress {Progress}) for {Series}, and nothing has been watched or unwatched there since.", _client.Name, target.MediaID, username, undoneProgress, snapshot.SeriesName);
            return new(SyncOutcome.UpToDate);
        }

        var token = account.Token;
        var media = await _client.GetMediaAsync(token, target.MediaID, cancellationToken).ConfigureAwait(false);
        if (media is null)
        {
            _logger.LogWarning("{Tracker} has no anime {MediaID}, mapped from {Series} (AniDB {AnidbID}).", _client.Name, target.MediaID, snapshot.SeriesName, snapshot.AnidbAnimeID);
            return new(SyncOutcome.NotOnTracker);
        }

        // A rewatch from before a completed entry's last change may be in it already: the user entered it
        // by hand, or the save went through and its answer got lost. It is not counted once more.
        if (media.Entry is { Status: ListStatus.Completed, UpdatedAt: { } updatedAt } && snapshot.Rewatched.Any(Known))
        {
            _logger.LogInformation("{Tracker} {MediaID} was changed for {User} after {Series} was rewatched; that rewatch is not counted.", _client.Name, target.MediaID, username, snapshot.SeriesName);
            snapshot = snapshot with { Rewatched = snapshot.Rewatched.Where(e => !Known(e)).ToHashSet() };
        }

        bool Known(int episode) => snapshot.Episodes.GetValueOrDefault(episode) <= media.Entry!.UpdatedAt;

        // The same from what the plugin remembers, for an entry without the time of its last change.
        var rewatchedAt = snapshot.Rewatched.Contains(target.SourceStart) ? snapshot.Episodes.GetValueOrDefault(target.SourceStart) : null;
        if (rewatchedAt is { } at && media.Entry is { Status: ListStatus.Completed } finished && memory?.CountedRewatch?.Invoke(target.MediaID, at) <= finished.Repeat)
        {
            _logger.LogDebug("{Tracker} {MediaID} already counts this rewatch for {User} ({Series}).", _client.Name, target.MediaID, username, snapshot.SeriesName);
            return new(SyncOutcome.UpToDate);
        }

        var planned = Planner(media, target, snapshot, account.Options);
        // Whatever the rules planned, nothing is lowered or overwritten.
        var update = planned is null ? null : EntryGuard.Apply(media, planned);
        if (planned is not null && update != planned)
            _logger.LogDebug("{Tracker} {MediaID} for {User}: planned ({Planned}), sending ({Update}) after the never-lower check.", _client.Name, target.MediaID, username, planned, update?.ToString() ?? "nothing");
        if (update is null)
        {
            _logger.LogDebug("{Tracker} {MediaID} is up to date for {User} ({Series}).", _client.Name, target.MediaID, username, snapshot.SeriesName);
            return new(SyncOutcome.UpToDate);
        }

        var change = Change(media, target, snapshot, update, account.DryRun);
        if (account.DryRun)
        {
            _logger.LogInformation("Dry run for {User}: would send {Tracker} update ({Update}) for {Series} (AniDB {AnidbID}); it has {Current}.", username, _client.Name, update, snapshot.SeriesName, snapshot.AnidbAnimeID, Describe(media));
            return new(SyncOutcome.DryRun, change);
        }

        if (update.Repeat is { } repeat && rewatchedAt is { } counted)
            memory?.CountRewatch?.Invoke(target.MediaID, counted, repeat);
        await _client.SaveEntryAsync(token, update, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Sent {Tracker} update for {User}: ({Update}) for {Series} (AniDB {AnidbID}); it had {Current}.", _client.Name, username, update, snapshot.SeriesName, snapshot.AnidbAnimeID, Describe(media));
        return new(SyncOutcome.Sent, change);
    }

    /// <summary>
    /// Undoes a change the plugin sent: deletes the entry when the change
    /// created it, else puts its status, progress, rewatch count and dates
    /// back to what they were before (clearing a date that was empty). Only when the entry still shows what the
    /// plugin last set, so an edit made on the tracker since is never
    /// overwritten; and an entry the user scored or wrote notes on is never
    /// deleted. When earlier episodes of the change are still watched, the
    /// entry stays, at their progress (see <see cref="KeptAfterUndo"/>). This
    /// is the one place progress is lowered.
    /// </summary>
    /// <param name="account">The user's account on this tracker.</param>
    /// <param name="username">The Shoko username, for the log.</param>
    /// <param name="seriesName">The series, for the log.</param>
    /// <param name="episodeNumber">The unwatched episode, for the log.</param>
    /// <param name="change">The change to undo.</param>
    /// <param name="expected">The entry as the plugin last set it.</param>
    /// <param name="now">What is watched of the series now; <c>null</c> when it is gone.</param>
    /// <param name="cancellationToken">Stops the undo.</param>
    /// <returns>What happened, with the part of the change that stays, for a later unwatch.</returns>
    /// <exception cref="TrackerException">A tracker request failed.</exception>
    public async Task<SyncResult> UndoAsync(TrackerAccount account, string username, string seriesName, int episodeNumber, SentChange change, TrackerEntry expected, SeriesSnapshot? now, CancellationToken cancellationToken)
    {
        var token = account.Token;
        var media = await _client.GetMediaAsync(token, change.MediaID, cancellationToken).ConfigureAwait(false);
        if (media is null)
        {
            _logger.LogWarning("Unwatch of {Series} episode {Episode} for {User}: {Tracker} has no anime {MediaID} any more; nothing undone.", seriesName, episodeNumber, username, _client.Name, change.MediaID);
            return new(SyncOutcome.NotOnTracker);
        }

        var current = media.Entry;
        if (current is null || !SameState(current, expected))
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: the {Tracker} entry {MediaID} was changed since the plugin set it ({Expected}); it has {Current}, so it is left alone.", seriesName, episodeNumber, username, _client.Name, change.MediaID, expected.Describe(), Describe(media));
            return new(SyncOutcome.LeftAlone);
        }

        if (change.Prior is null && current.HasUserMarks)
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: the {Tracker} entry {MediaID} the plugin added has a score or notes by now, so it is left alone.", seriesName, episodeNumber, username, _client.Name, change.MediaID);
            return new(SyncOutcome.LeftAlone);
        }

        var kept = KeptAfterUndo(change, expected, now);
        if (kept is null && change.Prior is null)
        {
            await _client.DeleteEntryAsync(token, media, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Undid {Tracker} change for {User}: {Series} episode {Episode} was unwatched, so the list entry the plugin added for {MediaID} was deleted (it had {Current}).", _client.Name, username, seriesName, episodeNumber, change.MediaID, Describe(media));
            return new(SyncOutcome.Undone);
        }

        // With episodes of the change still watched, those can be undone later.
        var back = kept ?? change.Prior!;
        var left = kept is null ? null : change with { After = kept, Episodes = change.Episodes.Where(now!.Watched.ContainsKey).ToHashSet() };
        var restore = RestoreUpdate(back, current, media.ID);
        if (restore is null)
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: {Tracker} {MediaID} already shows {Back}; nothing to undo.", seriesName, episodeNumber, username, _client.Name, change.MediaID, back.Describe());
            return new(SyncOutcome.UpToDate, left);
        }

        await _client.SaveEntryAsync(token, restore, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Undid {Tracker} change for {User}: {Series} episode {Episode} was unwatched, so {MediaID} was put back to {Back} ({Update}); it had {Current}.", _client.Name, username, seriesName, episodeNumber, change.MediaID, back.Describe(), restore, Describe(media));
        return new(SyncOutcome.Undone, left);
    }

    /// <summary>
    /// The entry an undo leaves when earlier episodes of the change are
    /// still watched (episodes 1 to 3 went out as one change, and 3 is
    /// unwatched): at the progress they reach, never above what the plugin
    /// set. <c>null</c> when nothing above the progress from before the change
    /// is left, or the change was made to a completed entry: then the change
    /// is taken back as a whole.
    /// </summary>
    /// <param name="change">The change to undo.</param>
    /// <param name="expected">The entry as the plugin last set it.</param>
    /// <param name="now">What is watched of the series now.</param>
    internal static TrackerEntry? KeptAfterUndo(SentChange change, TrackerEntry expected, SeriesSnapshot? now)
    {
        if (now is null || change.Runs.Count is 0 || change.Prior is { Status: ListStatus.Completed })
            return null;
        var before = change.Prior?.Progress ?? 0;
        var progress = Math.Min(expected.Progress, SyncRules.ComputeProgress(change.Runs[0], now with { Related = now.RelatedTo(change.Runs[0], change.Runs) }, before));
        if (progress <= before)
            return null;
        return new TrackerEntry(
            expected.Status is not ListStatus.Completed ? expected.Status : change.Prior is { Status: ListStatus.Repeating } ? ListStatus.Repeating : ListStatus.Current,
            progress,
            change.Prior?.Repeat ?? 0,
            expected.StartedAt,
            change.Prior?.CompletedAt ?? FuzzyDate.None);
    }

    // Everything the plugin sets; the entry's ID and the user's own marks are not compared.
    private static bool SameState(TrackerEntry a, TrackerEntry b)
        => a.Status == b.Status && a.Progress == b.Progress && a.Repeat == b.Repeat && a.StartedAt == b.StartedAt && a.CompletedAt == b.CompletedAt;

    /// <summary>
    /// The update that puts an entry's status, progress, rewatch count and
    /// dates back; a date that was empty before is cleared
    /// (<see cref="FuzzyDate.None"/>). <c>null</c> when they already match.
    /// </summary>
    internal static EntryUpdate? RestoreUpdate(TrackerEntry prior, TrackerEntry current, int mediaID)
    {
        ListStatus? status = prior.Status is { } s && s != current.Status ? s : null;
        int? progress = prior.Progress != current.Progress ? prior.Progress : null;
        int? repeat = prior.Repeat != current.Repeat ? prior.Repeat : null;
        var started = prior.StartedAt != current.StartedAt ? prior.StartedAt : null;
        var completed = prior.CompletedAt != current.CompletedAt ? prior.CompletedAt : null;
        return status is null && progress is null && repeat is null && started is null && completed is null
            ? null
            : new EntryUpdate(mediaID, Status: status, Progress: progress, Repeat: repeat, StartedAt: started, CompletedAt: completed);
    }

    private static SentChange Change(TrackerMedia media, MappingTarget target, SeriesSnapshot snapshot, EntryUpdate update, bool dryRun)
    {
        var prior = media.Entry;
        var before = prior?.Progress ?? 0;
        var after = update.Progress ?? before;
        var episodes = new HashSet<int> { snapshot.TriggerEpisodeNumber };
        List<MappingTarget> runs = [target, .. snapshot.Related.Select(r => r.Target)];
        foreach (var run in runs.Where(t => t.Scope == snapshot.Scope))
        {
            foreach (var number in snapshot.Watched.Keys)
            {
                if (run.ProgressAt(number) is { } onTracker && onTracker > before && onTracker <= after)
                    episodes.Add(number);
            }
        }

        var left = new TrackerEntry(
            update.Status ?? (prior is null ? ListStatus.Current : prior.Status),
            after,
            update.Repeat ?? prior?.Repeat ?? 0,
            update.StartedAt ?? prior?.StartedAt ?? FuzzyDate.None,
            update.CompletedAt ?? prior?.CompletedAt ?? FuzzyDate.None);
        return new SentChange(media.ID, prior, left, episodes, dryRun) { Runs = runs };
    }

    /// <summary>Episodes as shown: S1 for a special.</summary>
    internal static string EpisodeLabel(EpisodeScope scope, params IEnumerable<int> episodes)
        => string.Join(", ", episodes.Select(e => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(scope is EpisodeScope.Special ? "S" : "")}{e}")));

    private static string Describe(TrackerMedia media)
        => media.Entry is { } entry
            ? $"{(entry.Status is { } s ? s.ToString().ToUpperInvariant() : "no status")} at {entry.Progress}/{media.Episodes?.ToString() ?? "?"}"
            : $"no entry (0/{media.Episodes?.ToString() ?? "?"})";
}
