// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// One Shoko series a user has watched something of, for "Sync my history".
/// </summary>
/// <param name="SeriesID">The Shoko series.</param>
/// <param name="Name">Its name.</param>
/// <param name="AnidbAnimeID">Its AniDB anime ID.</param>
/// <param name="LinkedMediaIDs">Shoko's AniList links for it, best first.</param>
/// <param name="Regular">The watched regular episodes and when each was last played.</param>
/// <param name="Specials">The watched specials and when each was last played.</param>
public sealed record WatchedSeries(int SeriesID, string Name, int AnidbAnimeID, IReadOnlyList<int> LinkedMediaIDs, IReadOnlyDictionary<int, DateTime?> Regular, IReadOnlyDictionary<int, DateTime?> Specials)
{
    /// <summary>The MAL IDs on the AniList entries Shoko links the series to, best first.</summary>
    public IReadOnlyList<int> LinkedMalIDs { get; init; } = [];
}

/// <summary>
/// Every series a user has watched something of.
/// </summary>
public interface IWatchHistorySource
{
    /// <summary>The user's watched series.</summary>
    IReadOnlyList<WatchedSeries> Get(IUser user);
}

/// <summary>
/// Reads a user's watch history out of Shoko: watched means a last played
/// time, as everywhere else in the plugin.
/// </summary>
public sealed class ShokoWatchHistory(IMetadataService metadata, IUserDataService userData) : IWatchHistorySource
{
    /// <inheritdoc/>
    public IReadOnlyList<WatchedSeries> Get(IUser user)
    {
        var result = new List<WatchedSeries>();
        foreach (var series in metadata.GetAllShokoSeries())
        {
            var regular = new Dictionary<int, DateTime?>();
            var specials = new Dictionary<int, DateTime?>();
            foreach (var episode in series.Episodes)
            {
                if (ShokoAdapter.ScopeOf(episode) is not { } scope)
                    continue;
                var data = userData.GetEpisodeUserData(episode, user);
                if (!data.LastPlayedAt.HasValue)
                    continue;
                (scope is EpisodeScope.Regular ? regular : specials)[episode.EpisodeNumber] = data.LastPlayedAt;
            }

            if (regular.Count > 0 || specials.Count > 0)
                result.Add(new WatchedSeries(series.LocalID, series.Title, series.AnidbAnimeID, ShokoAdapter.GetLinkedAnilistIDs(series), regular, specials) { LinkedMalIDs = ShokoAdapter.GetLinkedMalIDs(series) });
        }

        return result;
    }
}

/// <summary>
/// What "Sync my history" does with one tracker entry.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<HistoryVerdict>))]
public enum HistoryVerdict
{
    /// <summary>The preview found something to send.</summary>
    ToSend,
    /// <summary>The plugin already sent it (or a live sync for it is waiting, or the plugin undid it).</summary>
    AlreadySent,
    /// <summary>The tracker already has this progress, or a status at least as far along.</summary>
    TrackerAhead,
    /// <summary>Never synced: on the never-sync list, no mapping, or not on the tracker.</summary>
    NotSynced,
    /// <summary>Sent.</summary>
    Sent,
    /// <summary>Sending failed.</summary>
    Failed,
}

/// <summary>
/// One line of a history preview or report. Never carries a token.
/// </summary>
/// <param name="Series">The Shoko series.</param>
/// <param name="AnidbID">Its AniDB anime ID.</param>
/// <param name="MediaID">The tracker's anime ID; 0 when there is none.</param>
/// <param name="Verdict">What happens, or happened.</param>
/// <param name="Status">The status to send, when it changes.</param>
/// <param name="Progress">The progress to send, when it goes up.</param>
/// <param name="StartedAt">The start date to fill in, when the entry has none.</param>
/// <param name="CompletedAt">The completion date to fill in, when the entry has none.</param>
/// <param name="Has">What the tracker had when read.</param>
/// <param name="Reason">Why it is skipped, or how it failed.</param>
public sealed record HistoryItem(string Series, int AnidbID, int MediaID, HistoryVerdict Verdict, string? Status = null, int? Progress = null, string? StartedAt = null, string? CompletedAt = null, string? Has = null, string? Reason = null)
{
    // What the send needs to plan again from a fresh read; never serialized.
    internal Candidate? Source { get; init; }
}

/// <summary>
/// Where "Sync my history" is for one user and tracker, with its counts.
/// </summary>
/// <param name="Tracker">The tracker's ID.</param>
/// <param name="Phase"><c>none</c>, <c>previewing</c>, <c>ready</c>, <c>sending</c>, <c>done</c>, <c>stopped</c> or <c>failed</c>.</param>
/// <param name="At">When the preview was made.</param>
/// <param name="Done">Entries handled so far by the send.</param>
/// <param name="ToSend">Updates the preview would send (still to send, during a send).</param>
/// <param name="Sent">Updates sent.</param>
/// <param name="SkippedAlreadySent">Skipped: the plugin already sent them.</param>
/// <param name="SkippedTrackerAhead">Skipped: the tracker is already as far.</param>
/// <param name="NotSynced">Never synced: excluded, unmapped or not on the tracker.</param>
/// <param name="Failed">Updates that failed.</param>
/// <param name="Message">What went wrong, or what to do next.</param>
/// <param name="Items">One line per entry, those to send first.</param>
public sealed record HistoryReport(string Tracker, string Phase, DateTimeOffset? At, int Done, int ToSend, int Sent, int SkippedAlreadySent, int SkippedTrackerAhead, int NotSynced, int Failed, string? Message, IReadOnlyList<HistoryItem> Items);

/// <summary>
/// What one entry of a preview was planned from.
/// </summary>
internal sealed record Candidate(WatchedSeries Series, MappingTarget Target, SeriesSnapshot Snapshot);

/// <summary>
/// "Sync my history": sends a user's past Shoko watches to one tracker, once
/// and on demand. Going live never sends the past; this is the explicit way
/// to. A preview (a dry run) comes first and lists what would be sent; the
/// send then goes through that list.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The user's tracker list is read once, in bulk, for the preview.</item>
/// <item>Skipped: anything the plugin already sent (its state file keeps the
/// furthest it sent to each entry), a series a live sync is waiting for, an
/// entry whose change the plugin undid, and any entry where the tracker
/// already has the progress, or a status at least as far along. A completed,
/// dropped or rewatching entry is never changed.</item>
/// <item>The same rules and the same never-lower check as a live sync decide
/// the update; rewatches are never started. Dates are filled in only where
/// the entry has none.</item>
/// <item>Each entry is read again just before its update is sent, and planned
/// again from that read, so nothing changed meanwhile is overwritten or
/// lowered. Requests go through the tracker's shared rate limit.</item>
/// <item>Each sent update is written to the state file at once, so a send
/// that stops partway (a restart, a failure) is continued by running it
/// again, without sending anything twice.</item>
/// </list>
/// </remarks>
public sealed class HistorySync : IHostedService
{
    private readonly IReadOnlyList<TrackerLane> _lanes;

    private readonly IWatchHistorySource _history;

    private readonly IMappingSource _mappings;

    private readonly Func<TrackerSyncConfiguration> _config;

    private readonly PluginStateStore _state;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<(int UserID, string Tracker), Run> _runs = new();

    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// Creates the service.
    /// </summary>
    public HistorySync(IReadOnlyList<TrackerLane> lanes, IWatchHistorySource history, IMappingSource mappings, Func<TrackerSyncConfiguration> config, PluginStateStore state, TimeProvider time, ILogger logger)
    {
        _lanes = lanes;
        _history = history;
        _mappings = mappings;
        _config = config;
        _state = state;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// How far a status is along, for "at least as far along": planning,
    /// then watching or paused, then dropped, then completed or rewatching.
    /// </summary>
    public static int Rank(ListStatus status) => status switch
    {
        ListStatus.Planning => 0,
        ListStatus.Current or ListStatus.Paused => 1,
        ListStatus.Dropped => 2,
        ListStatus.Completed or ListStatus.Repeating => 3,
        _ => 0,
    };

    /// <summary>Where the user's history sync for a tracker is.</summary>
    /// <exception cref="ConnectException">The tracker is unknown.</exception>
    public HistoryReport Get(IUser user, string tracker)
    {
        var lane = Lane(tracker);
        return _runs.TryGetValue((user.LocalID, lane.ID), out var run) ? run.Report() : new HistoryReport(lane.ID, "none", null, 0, 0, 0, 0, 0, 0, 0, null, []);
    }

    /// <summary>
    /// Starts a preview in the background: nothing is sent.
    /// </summary>
    /// <exception cref="ConnectException">The tracker is unknown or not on for the user, or a history sync is already running.</exception>
    public HistoryReport StartPreview(IUser user, string tracker)
    {
        var lane = Lane(tracker);
        if (!IsActive(lane, user))
            throw new ConnectException($"Turn \"Sync my watches to {lane.Sync.Tracker.Name}\" on first. Dry run can stay on: the preview sends nothing.");
        var run = Begin(user, lane, "previewing");
        run.Task = Task.Run(() => PreviewAsync(user, lane, run, _stopping.Token));
        return run.Report();
    }

    /// <summary>
    /// Sends the last preview's updates in the background.
    /// </summary>
    /// <exception cref="ConnectException">There is no finished preview, the tracker is not live for the user, or a history sync is already running.</exception>
    public HistoryReport StartSend(IUser user, string tracker)
    {
        var lane = Lane(tracker);
        if (!_runs.TryGetValue((user.LocalID, lane.ID), out var previous) || previous.Phase is not ("ready" or "stopped" or "done" or "failed") || previous.Items.Count is 0)
            throw new ConnectException("Preview your history first.");
        if (!previous.Items.Any(i => i.Verdict is HistoryVerdict.ToSend or HistoryVerdict.Failed && i.Source is not null))
            throw new ConnectException("Nothing is left to send. Preview again to check.");
        if (!IsActive(lane, user))
            throw new ConnectException($"Turn \"Sync my watches to {lane.Sync.Tracker.Name}\" on first.");
        var run = Begin(user, lane, "sending", previous);
        run.Task = Task.Run(() => SendAsync(user, lane, run, _stopping.Token));
        return run.Report();
    }

    /// <summary>The running preview or send, for tests to wait on.</summary>
    internal Task? Running(IUser user, string tracker)
        => _runs.TryGetValue((user.LocalID, Lane(tracker).ID), out var run) ? run.Task : null;

    private Run Begin(IUser user, TrackerLane lane, string phase, Run? previous = null)
    {
        var key = (user.LocalID, lane.ID);
        lock (_runs)
        {
            if (_runs.TryGetValue(key, out var current) && current.Phase is "previewing" or "sending")
                throw new ConnectException($"A history sync for {lane.Sync.Tracker.Name} is already running.");
            var run = new Run(lane.ID) { Phase = phase, At = previous?.At ?? _time.GetUtcNow() };
            if (previous is not null)
                run.Items.AddRange(previous.Items);
            _runs[key] = run;
            return run;
        }
    }

    /// <summary>
    /// Works out what would be sent; sends nothing.
    /// </summary>
    internal async Task PreviewAsync(IUser user, TrackerLane lane, Run run, CancellationToken cancellationToken)
    {
        var tracker = lane.Sync.Tracker;
        try
        {
            var (account, list) = await WithAccount(user, lane, (token, ct) => tracker.GetListAsync(token, ct), cancellationToken).ConfigureAwait(false);
            var config = _config();
            var jobs = _state.Jobs;
            var candidates = new List<Candidate>();
            var items = new List<HistoryItem>();
            foreach (var series in _history.Get(user).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (account.Excluded.Contains(series.AnidbAnimeID))
                {
                    items.Add(new HistoryItem(series.Name, series.AnidbAnimeID, 0, HistoryVerdict.NotSynced, Reason: "on your never-sync list"));
                    continue;
                }

                var regular = await _mappings.GetAsync(series.AnidbAnimeID, tracker.ID, EpisodeScope.Regular, cancellationToken).ConfigureAwait(false);
                var specials = await _mappings.GetAsync(series.AnidbAnimeID, tracker.ID, EpisodeScope.Special, cancellationToken).ConfigureAwait(false);
                foreach (var (scope, watched, mapped, others) in new[] { (EpisodeScope.Regular, series.Regular, regular, series.Specials), (EpisodeScope.Special, series.Specials, specials, series.Regular) })
                {
                    if (watched.Count is 0)
                        continue;
                    var linked = SyncRules.ShokoLinksFor(tracker.ID, scope, series.LinkedMediaIDs, series.LinkedMalIDs, mapped, watched.Keys);
                    var targets = Targets(linked, mapped, config.UseShokoLinks, watched.Keys);
                    if (targets.Count is 0)
                    {
                        // Specials only count where the mapping file maps them; no mapping is the usual case.
                        if (scope is EpisodeScope.Regular)
                            items.Add(new HistoryItem(series.Name, series.AnidbAnimeID, 0, HistoryVerdict.NotSynced, Reason: $"no {tracker.Name} entry found"));
                        continue;
                    }

                    foreach (var target in targets)
                    {
                        var trigger = watched.Keys.Where(target.Contains).Max();
                        var snapshot = new SeriesSnapshot(series.Name, series.AnidbAnimeID, series.LinkedMediaIDs, watched, trigger, false, null, scope) { LinkedMalIDs = series.LinkedMalIDs, WatchedOther = [.. others.Keys] };
                        candidates.Add(new Candidate(series, target, snapshot with { Related = snapshot.RelatedTo(target, regular.Concat(specials)) }));
                    }
                }
            }

            // Anime not on the list yet: read once for their episode count and airing state.
            var missing = candidates.Select(c => c.Target.MediaID).Where(id => !list.ContainsKey(id)).Distinct().ToList();
            var info = missing.Count is 0
                ? new Dictionary<int, TrackerMedia>()
                : (await WithAccount(user, lane, (token, ct) => tracker.GetMediaInfoAsync(token, missing, ct), cancellationToken).ConfigureAwait(false)).Result;
            foreach (var candidate in candidates)
            {
                var media = list.GetValueOrDefault(candidate.Target.MediaID) ?? info.GetValueOrDefault(candidate.Target.MediaID);
                items.Add(media is null
                    ? new HistoryItem(candidate.Series.Name, candidate.Series.AnidbAnimeID, candidate.Target.MediaID, HistoryVerdict.NotSynced, Reason: $"{tracker.Name} has no anime {candidate.Target.MediaID}")
                    : Judge(user, lane.ID, account, candidate, media, jobs));
            }

            run.Finish("ready", Sorted(items), null);
            _logger.LogInformation("History preview for {User} on {Tracker}: {ToSend} to send, {AlreadySent} already sent, {Ahead} already as far on {Tracker}, {NotSynced} not synced. Nothing was sent.", user.Username, tracker.Name, Count(items, HistoryVerdict.ToSend), Count(items, HistoryVerdict.AlreadySent), Count(items, HistoryVerdict.TrackerAhead), tracker.Name, Count(items, HistoryVerdict.NotSynced));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            run.Finish("failed", [], "Shoko stopped before the preview finished. Preview again.");
        }
        catch (Exception ex) when (ex is TrackerException or ConnectException)
        {
            _logger.LogWarning("History preview for {User} on {Tracker} failed: {Message}", user.Username, tracker.Name, ex.Message);
            run.Finish("failed", [], ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "History preview for {User} on {Tracker} failed.", user.Username, tracker.Name);
            run.Finish("failed", [], "The preview failed; the Shoko log says why.");
        }
    }

    /// <summary>
    /// Sends the preview's updates, one after another, each planned again
    /// from a fresh read of its entry.
    /// </summary>
    internal async Task SendAsync(IUser user, TrackerLane lane, Run run, CancellationToken cancellationToken)
    {
        var tracker = lane.Sync.Tracker;
        try
        {
            var account = await lane.Account(user, cancellationToken).ConfigureAwait(false)
                ?? throw new ConnectException($"{tracker.Name} is not connected.");
            if (account.DryRun)
                throw new ConnectException($"Dry run is on for {tracker.Name}: turn it off to send. The preview shows what would be sent.");
            var refreshed = false;
            for (var i = 0; i < run.Items.Count; i++)
            {
                var item = run.Items[i];
                // A failed update is tried again when the send is run again.
                if (item.Verdict is not (HistoryVerdict.ToSend or HistoryVerdict.Failed) || item.Source is not { } candidate)
                    continue;
                if (cancellationToken.IsCancellationRequested)
                {
                    run.Finish("stopped", null, "Stopped before the end. Run it again to send the rest; nothing is sent twice.");
                    return;
                }

                while (true)
                {
                    try
                    {
                        run.Set(i, await SendOneAsync(user, lane, account, candidate, cancellationToken).ConfigureAwait(false));
                        break;
                    }
                    catch (TrackerAuthException) when (!refreshed && lane.ForceRefresh is not null)
                    {
                        // One refresh and one more try, as a live sync does.
                        refreshed = true;
                        account = await lane.ForceRefresh(user, cancellationToken).ConfigureAwait(false) ?? throw new TrackerAuthException($"{tracker.Name} refused the token.");
                    }
                }
            }

            run.Finish("done", null, null);
            _logger.LogInformation("History sync for {User} on {Tracker} done: {Sent} sent, {AlreadySent} already sent, {Ahead} already as far on {Tracker}, {Failed} failed.", user.Username, tracker.Name, run.Count(HistoryVerdict.Sent), run.Count(HistoryVerdict.AlreadySent), run.Count(HistoryVerdict.TrackerAhead), tracker.Name, run.Count(HistoryVerdict.Failed));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            run.Finish("stopped", null, "Shoko stopped before the end. Run it again to send the rest; nothing is sent twice.");
        }
        catch (TrackerAuthException ex)
        {
            _logger.LogWarning("History sync for {User} on {Tracker} stopped: {Message}", user.Username, tracker.Name, ex.Message);
            run.Finish("stopped", null, $"{ex.Message} Connect again, then run it again to send the rest.");
        }
        catch (ConnectException ex)
        {
            run.Finish("ready", null, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "History sync for {User} on {Tracker} failed.", user.Username, tracker.Name);
            run.Finish("stopped", null, "The send stopped; the Shoko log says why. Run it again to send the rest.");
        }
    }

    private async Task<HistoryItem> SendOneAsync(IUser user, TrackerLane lane, TrackerAccount account, Candidate candidate, CancellationToken cancellationToken)
    {
        var tracker = lane.Sync.Tracker;
        var series = candidate.Series;
        try
        {
            var media = await tracker.GetMediaAsync(account.Token, candidate.Target.MediaID, cancellationToken).ConfigureAwait(false);
            if (media is null)
                return new HistoryItem(series.Name, series.AnidbAnimeID, candidate.Target.MediaID, HistoryVerdict.NotSynced, Reason: $"{tracker.Name} has no anime {candidate.Target.MediaID} any more");

            // Planned again from what the tracker has now: a live sync or an edit on the site may have moved it.
            var item = Judge(user, lane.ID, account, candidate, media, _state.Jobs);
            if (item.Verdict is not HistoryVerdict.ToSend || Update(account, candidate, media) is not { } update)
                return item;

            await tracker.SaveEntryAsync(account.Token, update, cancellationToken).ConfigureAwait(false);
            _state.RecordSent(user.LocalID, lane.ID, media.ID, update.Status ?? media.Entry?.Status ?? ListStatus.Current, update.Progress ?? media.Entry?.Progress ?? 0, _time.GetUtcNow());
            _state.Flush();
            _logger.LogInformation("History sync for {User}: sent {Tracker} update ({Update}) for {Series} (AniDB {AnidbID}); it had {Current}.", user.Username, tracker.Name, update, series.Name, series.AnidbAnimeID, Describe(media));
            return item with { Verdict = HistoryVerdict.Sent };
        }
        catch (TrackerAuthException)
        {
            throw;
        }
        catch (TrackerException ex)
        {
            _logger.LogWarning("History sync for {User}: {Tracker} update for {Series} (AniDB {AnidbID}) failed: {Message}", user.Username, tracker.Name, series.Name, series.AnidbAnimeID, ex.Message);
            return new HistoryItem(series.Name, series.AnidbAnimeID, candidate.Target.MediaID, HistoryVerdict.Failed, Reason: ex.Message) { Source = candidate };
        }
    }

    /// <summary>
    /// What to do with one entry, given what the tracker has.
    /// </summary>
    internal HistoryItem Judge(IUser user, string trackerID, TrackerAccount account, Candidate candidate, TrackerMedia media, IReadOnlyList<SavedJob> jobs)
    {
        var series = candidate.Series;
        HistoryItem Skip(HistoryVerdict verdict, string reason)
            => new(series.Name, series.AnidbAnimeID, media.ID, verdict, Has: Describe(media), Reason: reason) { Source = candidate };

        if (jobs.Any(j => j.UserID == user.LocalID && j.SeriesID == series.SeriesID && !j.Undo && (j.Trackers is null || j.Trackers.Contains(trackerID))))
            return Skip(HistoryVerdict.AlreadySent, "a live sync for it is waiting in the queue");
        if (_state.ActiveUndo(user.LocalID, trackerID, media.ID, candidate.Snapshot.WatchedState, _time.GetUtcNow()) is not null)
            return Skip(HistoryVerdict.AlreadySent, "the plugin sent this and you undid it");

        var sent = _state.LastSent(user.LocalID, trackerID, media.ID);
        if (media.Entry?.Status is ListStatus.Completed or ListStatus.Dropped or ListStatus.Repeating)
            return sent is not null
                ? Skip(HistoryVerdict.AlreadySent, "the plugin already sent it")
                : Skip(HistoryVerdict.TrackerAhead, $"it is {media.Entry.Status.Value.ToString().ToUpperInvariant()} there, which is never changed");

        var update = Update(account, candidate, media);
        if (update is null)
            return sent is not null
                ? Skip(HistoryVerdict.AlreadySent, "the plugin already sent it")
                : Skip(HistoryVerdict.TrackerAhead, "the tracker already has this progress and status");
        if (sent is { } s && s.Progress >= (update.Progress ?? 0) && (update.Status is not { } to || s.Status is { } was && Rank(was) >= Rank(to)))
            return Skip(HistoryVerdict.AlreadySent, $"the plugin already sent progress {s.Progress}");

        return new HistoryItem(series.Name, series.AnidbAnimeID, media.ID, HistoryVerdict.ToSend,
            update.Status is { } status ? status.ToString().ToUpperInvariant() : null,
            update.Progress,
            update.StartedAt?.ToString(),
            update.CompletedAt?.ToString(),
            Describe(media)) { Source = candidate };
    }

    /// <summary>
    /// The update for an entry: the live rules, without rewatches, then the
    /// never-lower check; <c>null</c> when there is no progress or status to
    /// send (dates alone are never sent).
    /// </summary>
    private static EntryUpdate? Update(TrackerAccount account, Candidate candidate, TrackerMedia media)
    {
        if (media.Entry?.Status is ListStatus.Completed or ListStatus.Dropped or ListStatus.Repeating)
            return null;
        var planned = SyncRules.Plan(media, candidate.Target, candidate.Snapshot, account.Options with { SyncRewatches = false });
        var update = planned is null ? null : EntryGuard.Apply(media, planned);
        return update is { Status: null, Progress: null } ? null : update;
    }

    /// <summary>
    /// A series' targets with watched episodes: Shoko's links first, else the
    /// mapping file, and the mapping file's targets for watched episodes the
    /// links do not cover (a second cour).
    /// </summary>
    private static List<MappingTarget> Targets(IReadOnlyList<int> linked, IReadOnlyList<MappingTarget> mapped, bool useShokoLinks, IEnumerable<int> watched)
    {
        var numbers = watched.ToList();
        var targets = SyncRules.ResolveTargets(linked, mapped, useShokoLinks).ToList();
        foreach (var number in numbers.Where(n => !targets.Any(t => t.Contains(n))))
            targets.AddRange(mapped.Where(t => t.Contains(number) && !targets.Contains(t)));
        return [.. targets.Where(t => numbers.Any(t.Contains)).Distinct()];
    }

    private async Task<(TrackerAccount Account, T Result)> WithAccount<T>(IUser user, TrackerLane lane, Func<string, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        var account = await lane.Account(user, cancellationToken).ConfigureAwait(false)
            ?? throw new ConnectException($"{lane.Sync.Tracker.Name} is not connected.");
        try
        {
            return (account, await read(account.Token, cancellationToken).ConfigureAwait(false));
        }
        catch (TrackerAuthException) when (lane.ForceRefresh is not null)
        {
            account = await lane.ForceRefresh(user, cancellationToken).ConfigureAwait(false)
                ?? throw new ConnectException($"{lane.Sync.Tracker.Name} refused the token. Connect again.");
            return (account, await read(account.Token, cancellationToken).ConfigureAwait(false));
        }
    }

    private bool IsActive(TrackerLane lane, IUser user)
    {
        try
        {
            return lane.IsActive(user);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to read the {Tracker} settings of {User}.", lane.Sync.Tracker.Name, user.Username);
            return false;
        }
    }

    private TrackerLane Lane(string tracker)
        => _lanes.FirstOrDefault(l => string.Equals(l.ID, tracker, StringComparison.OrdinalIgnoreCase))
            ?? throw new ConnectException($"Unknown tracker \"{tracker}\".");

    private static List<HistoryItem> Sorted(IEnumerable<HistoryItem> items)
        => [.. items.OrderBy(i => i.Verdict).ThenBy(i => i.Series, StringComparer.OrdinalIgnoreCase)];

    private static int Count(IEnumerable<HistoryItem> items, HistoryVerdict verdict) => items.Count(i => i.Verdict == verdict);

    private static string Describe(TrackerMedia media)
        => media.Entry is { } entry
            ? $"{(entry.Status is { } s ? s.ToString().ToUpperInvariant() : "no status")} at {entry.Progress}/{media.Episodes?.ToString() ?? "?"}"
            : $"not on your list (0/{media.Episodes?.ToString() ?? "?"})";

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        var running = _runs.Values.Select(r => r.Task).OfType<Task>().ToList();
        try
        {
            await Task.WhenAll(running).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Each run records how it ended; the state file has every update sent.
        }

        _state.Flush();
    }

    /// <summary>One preview or send, kept in memory.</summary>
    internal sealed class Run(string tracker)
    {
        private readonly Lock _lock = new();

        public string Tracker { get; } = tracker;

        public string Phase { get; set; } = "none";

        public DateTimeOffset? At { get; set; }

        public string? Message { get; set; }

        public List<HistoryItem> Items { get; } = [];

        public int Done { get; set; }

        public Task? Task { get; set; }

        public void Set(int index, HistoryItem item)
        {
            lock (_lock)
            {
                Items[index] = item;
                Done++;
            }
        }

        public void Finish(string phase, List<HistoryItem>? items, string? message)
        {
            lock (_lock)
            {
                if (items is not null)
                {
                    Items.Clear();
                    Items.AddRange(items);
                }

                Phase = phase;
                Message = message;
            }
        }

        public int Count(HistoryVerdict verdict)
        {
            lock (_lock)
                return Items.Count(i => i.Verdict == verdict);
        }

        public HistoryReport Report()
        {
            lock (_lock)
            {
                int C(HistoryVerdict v) => Items.Count(i => i.Verdict == v);
                return new HistoryReport(Tracker, Phase, At, Done, C(HistoryVerdict.ToSend), C(HistoryVerdict.Sent), C(HistoryVerdict.AlreadySent), C(HistoryVerdict.TrackerAhead), C(HistoryVerdict.NotSynced), C(HistoryVerdict.Failed), Message, [.. Items]);
            }
        }
    }
}
