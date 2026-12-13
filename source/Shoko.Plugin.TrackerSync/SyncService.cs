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
public sealed record SentChange(int MediaID, TrackerEntry? Prior, TrackerEntry After, IReadOnlySet<int> Episodes, bool DryRun);

/// <summary>
/// What a sync did for one target, with the change it made.
/// </summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Change">The change sent or logged, for <see cref="SyncOutcome.Sent"/> and <see cref="SyncOutcome.DryRun"/>.</param>
public sealed record SyncResult(SyncOutcome Outcome, SentChange? Change = null);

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
    /// the target the triggering episode falls in, and says what changed.
    /// </summary>
    /// <param name="account">The user's account on this tracker; <c>null</c> when they have none active.</param>
    /// <param name="username">The Shoko username, for the log.</param>
    /// <param name="snapshot">What the user has watched of the series.</param>
    /// <param name="cancellationToken">Stops the sync.</param>
    /// <exception cref="TrackerException">A tracker request failed.</exception>
    /// <param name="undone">Says, for a tracker anime ID, the progress of a change to it the plugin undid while Shoko's watched state has not changed since; such an entry is left alone.</param>
    public async Task<IReadOnlyList<SyncResult>> SyncDetailedAsync(TrackerAccount? account, string username, SeriesSnapshot snapshot, CancellationToken cancellationToken, Func<int, int?>? undone = null)
    {
        if (account is null || string.IsNullOrWhiteSpace(account.Token))
            return [new(SyncOutcome.Inactive)];

        if (account.Excluded.Contains(snapshot.AnidbAnimeID))
        {
            _logger.LogInformation("Skipped {Tracker} for {User}: {Series} (AniDB {AnidbID}) is on their never-sync list.", _client.Name, username, snapshot.SeriesName, snapshot.AnidbAnimeID);
            return [new(SyncOutcome.Excluded)];
        }

        // Going live never sends the past: a watch (or a queued or retried one)
        // from before live sync was turned on stays a dry-run matter.
        if (!account.DryRun && account.LiveSince is { } liveSince && snapshot.WatchedAt is { } watchedAt && watchedAt < liveSince)
        {
            _logger.LogInformation("Skipped {Tracker} for {User}: {Series} (AniDB {AnidbID}) episode {Episode} is from before live sync was turned on (watched {WatchedAt:u}, live since {LiveSince:u}).", _client.Name, username, snapshot.SeriesName, snapshot.AnidbAnimeID, snapshot.TriggerEpisodeNumber, watchedAt, liveSince);
            return [new(SyncOutcome.BeforeLive)];
        }

        var config = _config();
        var mapped = await _mappings.GetAsync(snapshot.AnidbAnimeID, _client.ID, snapshot.Scope, cancellationToken).ConfigureAwait(false);
        var other = await _mappings.GetAsync(snapshot.AnidbAnimeID, _client.ID, snapshot.Scope is EpisodeScope.Special ? EpisodeScope.Regular : EpisodeScope.Special, cancellationToken).ConfigureAwait(false);
        // Shoko's links come from the AniList metadata plugin: AniList entries, and for MAL the
        // MAL IDs stored on them (a fallback only, when the mapping file has nothing for the episode).
        var linked = SyncRules.ShokoLinksFor(_client.ID, snapshot.Scope, snapshot.LinkedMediaIDs, snapshot.LinkedMalIDs, mapped, [snapshot.TriggerEpisodeNumber]);
        if (_client.ID == TrackerIDs.MyAnimeList && linked.Count > 0 && config.UseShokoLinks)
            _logger.LogInformation("No mapping-file entry on {Tracker} for {Series} (AniDB {AnidbID}) episode {Episode}; using the MAL ID from Shoko's AniList data ({MalIDs}).", _client.Name, snapshot.SeriesName, snapshot.AnidbAnimeID, EpisodeLabel(snapshot), string.Join(", ", linked));
        var targets = SyncRules.ResolveTargets(linked, mapped, config.UseShokoLinks, snapshot.TriggerEpisodeNumber)
            .Where(t => t.Contains(snapshot.TriggerEpisodeNumber))
            .ToList();
        if (targets.Count is 0)
        {
            _logger.LogInformation("No {Tracker} entry found for {Series} (AniDB {AnidbID}) episode {Episode}; nothing sent for {User}.", _client.Name, snapshot.SeriesName, snapshot.AnidbAnimeID, EpisodeLabel(snapshot), username);
            return [new(SyncOutcome.NoTarget)];
        }

        var token = account.Token;
        var results = new List<SyncResult>();
        foreach (var target in targets)
        {
            // An undone change is not sent again until Shoko's watched state changes.
            if (undone?.Invoke(target.MediaID) is { } undoneProgress)
            {
                _logger.LogInformation("Skipped {Tracker} {MediaID} for {User}: the plugin undid its change (progress {Progress}) for {Series}, and nothing has been watched or unwatched there since.", _client.Name, target.MediaID, username, undoneProgress, snapshot.SeriesName);
                results.Add(new(SyncOutcome.UpToDate));
                continue;
            }

            var media = await _client.GetMediaAsync(token, target.MediaID, cancellationToken).ConfigureAwait(false);
            if (media is null)
            {
                _logger.LogWarning("{Tracker} has no anime {MediaID}, mapped from {Series} (AniDB {AnidbID}).", _client.Name, target.MediaID, snapshot.SeriesName, snapshot.AnidbAnimeID);
                results.Add(new(SyncOutcome.NotOnTracker));
                continue;
            }

            var planned = Planner(media, target, snapshot with { Related = snapshot.RelatedTo(target, mapped.Concat(other)) }, account.Options);
            // Whatever the rules planned, nothing is lowered or overwritten.
            var update = planned is null ? null : EntryGuard.Apply(media, planned);
            if (planned is not null && update != planned)
                _logger.LogDebug("{Tracker} {MediaID} for {User}: planned ({Planned}), sending ({Update}) after the never-lower check.", _client.Name, target.MediaID, username, planned, update?.ToString() ?? "nothing");
            if (update is null)
            {
                _logger.LogDebug("{Tracker} {MediaID} is up to date for {User} ({Series}).", _client.Name, target.MediaID, username, snapshot.SeriesName);
                results.Add(new(SyncOutcome.UpToDate));
                continue;
            }

            var change = Change(media, target, snapshot, update, account.DryRun);
            if (account.DryRun)
            {
                _logger.LogInformation("Dry run for {User}: would send {Tracker} update ({Update}) for {Series} (AniDB {AnidbID}); it has {Current}.", username, _client.Name, update, snapshot.SeriesName, snapshot.AnidbAnimeID, Describe(media));
                results.Add(new(SyncOutcome.DryRun, change));
                continue;
            }

            await _client.SaveEntryAsync(token, update, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Sent {Tracker} update for {User}: ({Update}) for {Series} (AniDB {AnidbID}); it had {Current}.", _client.Name, username, update, snapshot.SeriesName, snapshot.AnidbAnimeID, Describe(media));
            results.Add(new(SyncOutcome.Sent, change));
        }

        return results;
    }

    /// <summary>
    /// Undoes a change the plugin sent: deletes the entry when the change
    /// created it, else puts its status, progress, rewatch count and dates
    /// back to what they were before (clearing a date that was empty). Only when the entry still shows what the
    /// plugin last set, so an edit made on the tracker since is never
    /// overwritten; and an entry the user scored or wrote notes on is never
    /// deleted. This is the one place progress is lowered.
    /// </summary>
    /// <param name="account">The user's account on this tracker.</param>
    /// <param name="username">The Shoko username, for the log.</param>
    /// <param name="seriesName">The series, for the log.</param>
    /// <param name="episodeNumber">The unwatched episode, for the log.</param>
    /// <param name="change">The change to undo.</param>
    /// <param name="expected">The entry as the plugin last set it.</param>
    /// <param name="cancellationToken">Stops the undo.</param>
    /// <exception cref="TrackerException">A tracker request failed.</exception>
    public async Task<SyncOutcome> UndoAsync(TrackerAccount account, string username, string seriesName, int episodeNumber, SentChange change, TrackerEntry expected, CancellationToken cancellationToken)
    {
        var token = account.Token;
        var media = await _client.GetMediaAsync(token, change.MediaID, cancellationToken).ConfigureAwait(false);
        if (media is null)
        {
            _logger.LogWarning("Unwatch of {Series} episode {Episode} for {User}: {Tracker} has no anime {MediaID} any more; nothing undone.", seriesName, episodeNumber, username, _client.Name, change.MediaID);
            return SyncOutcome.NotOnTracker;
        }

        var current = media.Entry;
        if (current is null || !SameState(current, expected))
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: the {Tracker} entry {MediaID} was changed since the plugin set it ({Expected}); it has {Current}, so it is left alone.", seriesName, episodeNumber, username, _client.Name, change.MediaID, expected.Describe(), Describe(media));
            return SyncOutcome.LeftAlone;
        }

        if (change.Prior is null && current.HasUserMarks)
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: the {Tracker} entry {MediaID} the plugin added has a score or notes by now, so it is left alone.", seriesName, episodeNumber, username, _client.Name, change.MediaID);
            return SyncOutcome.LeftAlone;
        }

        if (change.Prior is null)
        {
            await _client.DeleteEntryAsync(token, media, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Undid {Tracker} change for {User}: {Series} episode {Episode} was unwatched, so the list entry the plugin added for {MediaID} was deleted (it had {Current}).", _client.Name, username, seriesName, episodeNumber, change.MediaID, Describe(media));
            return SyncOutcome.Undone;
        }

        var restore = RestoreUpdate(change.Prior, current, media.ID);
        if (restore is null)
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: {Tracker} {MediaID} already shows {Prior}; nothing to undo.", seriesName, episodeNumber, username, _client.Name, change.MediaID, change.Prior.Describe());
            return SyncOutcome.UpToDate;
        }

        await _client.SaveEntryAsync(token, restore, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Undid {Tracker} change for {User}: {Series} episode {Episode} was unwatched, so {MediaID} was put back to {Prior} ({Update}); it had {Current}.", _client.Name, username, seriesName, episodeNumber, change.MediaID, change.Prior.Describe(), restore, Describe(media));
        return SyncOutcome.Undone;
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
        foreach (var number in snapshot.Watched.Keys)
        {
            if (target.ProgressAt(number) is { } onTracker && onTracker > before && onTracker <= after)
                episodes.Add(number);
        }

        var left = new TrackerEntry(
            update.Status ?? (prior is null ? ListStatus.Current : prior.Status),
            after,
            update.Repeat ?? prior?.Repeat ?? 0,
            update.StartedAt ?? prior?.StartedAt ?? FuzzyDate.None,
            update.CompletedAt ?? prior?.CompletedAt ?? FuzzyDate.None);
        return new SentChange(media.ID, prior, left, episodes, dryRun);
    }

    internal static string EpisodeLabel(SeriesSnapshot snapshot)
        => snapshot.Scope is EpisodeScope.Special ? $"S{snapshot.TriggerEpisodeNumber}" : snapshot.TriggerEpisodeNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Describe(TrackerMedia media)
        => media.Entry is { } entry
            ? $"{(entry.Status is { } s ? s.ToString().ToUpperInvariant() : "no status")} at {entry.Progress}/{media.Episodes?.ToString() ?? "?"}"
            : $"no entry (0/{media.Episodes?.ToString() ?? "?"})";
}
