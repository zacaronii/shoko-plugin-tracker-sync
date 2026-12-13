// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// One tracker as the queue sees it: its sync, whether a user has it on, and
/// the user's account on it.
/// </summary>
/// <param name="Sync">Syncs to the tracker.</param>
/// <param name="IsActive">Whether the user has the tracker on, with a token.</param>
/// <param name="Account">The user's account, with a usable token; <c>null</c> when they have none.</param>
/// <param name="ForceRefresh">Gets a new token after the tracker refused one; <c>null</c> when the tracker cannot refresh.</param>
/// <param name="MarkLive">The user's "live since" on the tracker, recording the given time when the tracker is live with none recorded; <c>null</c> when it is not live. A lane without it has no cutoff.</param>
/// <param name="TokenRefused">Marks the user's account disconnected (reconnect needed) after the tracker refused its token for good; <c>null</c> when the lane handles that itself.</param>
public sealed record TrackerLane(
    SyncService Sync,
    Func<IUser, bool> IsActive,
    Func<IUser, CancellationToken, Task<TrackerAccount?>> Account,
    Func<IUser, CancellationToken, Task<TrackerAccount?>>? ForceRefresh = null,
    Func<IUser, DateTimeOffset, DateTimeOffset?>? MarkLive = null,
    Action<IUser, string>? TokenRefused = null
)
{
    /// <summary>The tracker's ID.</summary>
    public string ID => Sync.Tracker.ID;
}

/// <summary>
/// The trackers, in the order they are synced.
/// </summary>
/// <param name="Lanes">One per tracker.</param>
/// <param name="State">What is kept between restarts; <c>null</c> keeps it in memory only.</param>
/// <param name="Recent">The users' recent syncs, for the Connect page.</param>
public sealed record TrackerLanes(IReadOnlyList<TrackerLane> Lanes, PluginStateStore? State = null, RecentSyncLog? Recent = null);

/// <summary>
/// Listens for Shoko users watching episodes, gathers the events of one
/// series for a few seconds, then syncs it to each tracker the user has on.
/// Failures are logged and, when they may pass, tried again later for that
/// tracker only; nothing is ever thrown back into Shoko.
/// </summary>
/// <remarks>
/// <para>A watch from before a tracker went live (its "live since") is never
/// sent live, including one still waiting in the queue or being retried.</para>
/// <para>An unwatch undoes the change the plugin sent for that episode, when
/// it comes within the user's undo window for the tracker. The sent changes
/// are kept in memory for a few hours, so a restart forgets them.</para>
/// <para>Jobs still waiting, or waiting for a retry, are saved to the
/// plugin's data folder (each second when they changed, and on stop) and
/// picked up again on start, so a restart does not drop a watch.</para>
/// </remarks>
public sealed class SyncQueue : BackgroundService
{
    internal const int MaxAttempts = 3;

    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    /// <summary>How much older than its event a last played time must be to count as an old watch.</summary>
    internal static readonly TimeSpan PlayedAtMargin = TimeSpan.FromMinutes(1);

    /// <summary>How long sent changes are kept for undo: the longest window plus the retries.</summary>
    internal static readonly TimeSpan SentChangeLifetime = TimeSpan.FromHours(3);

    private readonly IUserDataService _userData;

    private readonly IUserService _users;

    private readonly IMetadataService _metadata;

    private readonly Func<TrackerSyncConfiguration> _config;

    private readonly IReadOnlyList<TrackerLane> _lanes;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly PluginStateStore _state;

    private readonly RecentSyncLog _recent;

    // Bumped on every change to _pending; the jobs are saved when it moved.
    private long _jobsVersion;

    private long _savedJobsVersion;
    // Misses due for another try are looked for at most once a minute.
    private DateTimeOffset _nextRecheckScan = DateTimeOffset.MinValue;

    // UndoEpisodeID: 0 for a watch job of regular episodes (one per series), -1 for one of specials, else the unwatched episode.
    private readonly ConcurrentDictionary<(int UserID, int SeriesID, int UndoEpisodeID), Job> _pending = new();

    private readonly Lock _sentLock = new();

    private readonly List<SentRecord> _sent = [];

    private long _sentSequence;

    /// <summary>
    /// Constructed by Shoko through dependency injection.
    /// </summary>
    public SyncQueue(
        IUserDataService userData,
        IUserService users,
        IMetadataService metadata,
        ConfigurationProvider<TrackerSyncConfiguration> configurationProvider,
        TrackerLanes lanes,
        ILogger<SyncQueue> logger
    ) : this(userData, users, metadata, () => configurationProvider.Load(), lanes.Lanes, TimeProvider.System, logger, lanes.State, lanes.Recent) { }

    /// <summary>
    /// A queue with AniList only, read from the user's own settings and the
    /// plugin's accounts list.
    /// </summary>
    internal SyncQueue(
        IUserDataService userData,
        IUserService users,
        IMetadataService metadata,
        Func<IUser, TrackerSyncUserConfiguration?> ownSettings,
        Func<TrackerSyncConfiguration> config,
        SyncService sync,
        TimeProvider time,
        ILogger logger
    ) : this(userData, users, metadata, config, [AnilistLane(sync, new FuncSettingsStore(ownSettings), config, logger)], time, logger) { }

    internal SyncQueue(
        IUserDataService userData,
        IUserService users,
        IMetadataService metadata,
        Func<TrackerSyncConfiguration> config,
        IReadOnlyList<TrackerLane> lanes,
        TimeProvider time,
        ILogger logger,
        PluginStateStore? state = null,
        RecentSyncLog? recent = null
    )
    {
        _recent = recent ?? new RecentSyncLog();
        _state = state ?? PluginStateStore.InMemory(logger);
        _userData = userData;
        foreach (var saved in _state.Jobs)
        {
            var job = new Job(saved.UserID, saved.SeriesID, saved.EpisodeID, saved.Due, Math.Max(1, saved.Attempt), saved.Trackers is null ? null : [.. saved.Trackers], saved.EventAt, saved.Undo, saved.Repeats is null ? null : [.. saved.Repeats], saved.Recheck);
            _pending.TryAdd((saved.UserID, saved.SeriesID, saved.Slot), job);
        }

        _savedJobsVersion = _jobsVersion = 0;
        _users = users;
        _metadata = metadata;
        _config = config;
        _lanes = lanes;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// The AniList lane: the user's own settings when they hold a token, else
    /// the plugin's accounts list entry.
    /// </summary>
    public static TrackerLane AnilistLane(SyncService sync, IUserSettingsStore store, Func<TrackerSyncConfiguration> config, ILogger logger)
    {
        // Accounts list entries live in the plugin settings; their "live since" is kept in memory.
        var listLiveSince = new ConcurrentDictionary<int, DateTimeOffset>();

        TrackerSyncUserConfiguration? Own(IUser user)
        {
            try
            {
                return store.Load(user);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Unable to read the Tracker Sync user configuration of {User}.", user.Username);
                return null;
            }
        }

        AnilistUserSettings? Settings(IUser user) => ShokoAdapter.ResolveSettings(user.Username, Own(user), config());

        DateTimeOffset? MarkLive(IUser user, DateTimeOffset now)
        {
            var own = Own(user);
            if (own is not null && !string.IsNullOrWhiteSpace(own.AccessToken))
                return LiveSinceRecorder.Ensure(store, user, TrackerIDs.Anilist, now);
            if (Settings(user) is { IsActive: true, DryRun: false } listed)
                return listed.LiveSince ?? listLiveSince.GetOrAdd(user.LocalID, now);
            listLiveSince.TryRemove(user.LocalID, out _);
            return null;
        }

        void TokenRefused(IUser user, string reason)
        {
            var own = Own(user);
            if (own is null || string.IsNullOrWhiteSpace(own.AccessToken))
            {
                logger.LogWarning("AniList refused the token of {User} from the plugin's Accounts list: {Reason} Replace it there.", user.Username, reason);
                return;
            }

            // Like MyAnimeList: the token is cleared and the Connect page says to connect again.
            store.Update(user, c =>
            {
                c.AccessToken = null;
                c.AnilistStatus = $"Reconnect needed ({DateTimeOffset.UtcNow:u}): {reason}";
                c.UpdateLiveSince(TrackerIDs.Anilist, DateTimeOffset.UtcNow);
            });
            logger.LogWarning("AniList is disconnected for {User}: {Reason}", user.Username, reason);
        }

        return new TrackerLane(
            sync,
            user => Settings(user) is { IsActive: true },
            (user, _) => Task.FromResult(Settings(user) is { IsActive: true } s ? s.ToAnilistAccount(null) : null),
            MarkLive: MarkLive,
            TokenRefused: TokenRefused
        );
    }

    /// <summary>
    /// The MyAnimeList lane, with token refresh.
    /// </summary>
    public static TrackerLane MalLane(SyncService sync, MalAccountSource accounts)
        => new(sync, accounts.IsActive, accounts.GetAccountAsync, accounts.ForceRefreshAsync, accounts.MarkLive);

    /// <summary>
    /// The number of series waiting to be synced.
    /// </summary>
    internal int PendingCount => _pending.Count;

    /// <inheritdoc/>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _userData.EpisodeUserDataSaved += OnEpisodeUserDataSaved;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _userData.EpisodeUserDataSaved -= OnEpisodeUserDataSaved;
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        SaveState();
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                await ProcessDueAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal void OnEpisodeUserDataSaved(object? sender, EpisodeUserDataSavedEventArgs e)
    {
        try
        {
            // What the plugin last saw of the episode tells a rewatch from a re-mark; kept for every user.
            var rewatch = false;
            if (ShokoAdapter.ScopeOf(e.Episode) is not null && (e.Reason & (EpisodeUserDataSaveReason.LastPlayedAt | EpisodeUserDataSaveReason.PlaybackCount | EpisodeUserDataSaveReason.Import)) is not 0)
                rewatch = _state.ObservePlay(e.User.LocalID, e.Episode.LocalID, e.UserData.LastPlayedAt.HasValue, e.UserData.PlaybackCount) && !e.IsImport;

            var watch = ShokoAdapter.IsWatchEvent(e);
            if (!watch && !ShokoAdapter.IsUnwatchEvent(e))
                return;
            var active = ActiveLanes(e.User);
            if (active.Count is 0)
                return;

            var now = _time.GetUtcNow();
            if (!watch)
            {
                // Undo right away: a watch of the same series still waiting is built from Shoko's state when it runs.
                var undo = new Job(e.User.LocalID, e.Episode.ShokoSeriesID, e.Episode.LocalID, now, 1, null, now, Undo: true);
                _pending[(undo.UserID, undo.SeriesID, undo.EpisodeID)] = undo;
                Interlocked.Increment(ref _jobsVersion);
                return;
            }

            // An undo of this episode still waiting is off: it is watched after all.
            if (_pending.TryRemove((e.User.LocalID, e.Episode.ShokoSeriesID, e.Episode.LocalID), out _))
                Interlocked.Increment(ref _jobsVersion);

            // A tracker switched live outside the Connect page gets its "live since" now, so this watch counts.
            foreach (var lane in active)
                MarkLive(lane, e.User, now);
            var due = now + TimeSpan.FromSeconds(Math.Max(0, _config().DebounceSeconds));
            var key = (e.User.LocalID, e.Episode.ShokoSeriesID, ShokoAdapter.ScopeOf(e.Episode) is EpisodeScope.Special ? -1 : 0);
            // Rewatches gathered in the same batch stay known.
            var repeats = _pending.TryGetValue(key, out var earlier) ? earlier.Repeats ?? [] : ImmutableHashSet<int>.Empty;
            repeats = rewatch ? repeats.Add(e.Episode.LocalID) : repeats.Remove(e.Episode.LocalID);
            var job = new Job(e.User.LocalID, e.Episode.ShokoSeriesID, e.Episode.LocalID, due, 1, null, now, Repeats: repeats);
            _pending[key] = job;
            Interlocked.Increment(ref _jobsVersion);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to queue a sync.");
        }
    }

    /// <summary>
    /// Runs every job that is due, one after another.
    /// </summary>
    internal async Task ProcessDueAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        QueueDueRechecks(now);
        var due = _pending.Where(p => p.Value.Due <= now).OrderBy(p => p.Value.Due).ToList();
        foreach (var (key, job) in due)
        {
            // Skip it when a newer event replaced it in the meantime.
            if (!_pending.TryRemove(new KeyValuePair<(int, int, int), Job>(key, job)))
                continue;
            Interlocked.Increment(ref _jobsVersion);

            try
            {
                var failed = job.Undo
                    ? await RunUndoAsync(job, cancellationToken).ConfigureAwait(false)
                    : await RunAsync(job, cancellationToken).ConfigureAwait(false);
                if (failed.Count > 0)
                {
                    var retry = job with { Due = _time.GetUtcNow() + RetryDelay * job.Attempt, Attempt = job.Attempt + 1, Trackers = [.. failed] };
                    _pending.TryAdd(key, retry);
                    Interlocked.Increment(ref _jobsVersion);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sync for user {UserID}, series {SeriesID} failed.", job.UserID, job.SeriesID);
            }
        }

        SaveState();
    }

    /// <summary>
    /// Queues another try of each watch that found no entry and is due
    /// (<see cref="PluginStateStore.MissedRecheckInterval"/>), for its tracker
    /// only. It runs the normal sync, which reads the mapping file as it is
    /// now (downloaded again once a day), so a mapping added since is used.
    /// A watch of the series already waiting covers it.
    /// </summary>
    private void QueueDueRechecks(DateTimeOffset now)
    {
        if (now < _nextRecheckScan)
            return;
        _nextRecheckScan = now + TimeSpan.FromMinutes(1);
        foreach (var missed in _state.TakeDueMissed(now))
        {
            var job = new Job(missed.UserID, missed.SeriesID, missed.EpisodeID, now, 1, [missed.Tracker], missed.EventAt, Recheck: true);
            if (_pending.TryAdd((missed.UserID, missed.SeriesID, missed.Slot), job))
                Interlocked.Increment(ref _jobsVersion);
        }
    }

    /// <summary>
    /// Writes what is kept between restarts, when it changed.
    /// </summary>
    internal void SaveState()
    {
        try
        {
            var version = Interlocked.Read(ref _jobsVersion);
            if (version != Interlocked.Read(ref _savedJobsVersion))
            {
                _state.SetJobs(_pending.Select(p => new SavedJob
                {
                    UserID = p.Value.UserID,
                    SeriesID = p.Value.SeriesID,
                    EpisodeID = p.Value.EpisodeID,
                    Slot = p.Key.UndoEpisodeID,
                    Due = p.Value.Due,
                    Attempt = p.Value.Attempt,
                    Trackers = p.Value.Trackers is null ? null : [.. p.Value.Trackers],
                    EventAt = p.Value.EventAt,
                    Undo = p.Value.Undo,
                    Repeats = p.Value.Repeats is null ? null : [.. p.Value.Repeats],
                    Recheck = p.Value.Recheck,
                }));
                Interlocked.Exchange(ref _savedJobsVersion, version);
            }

            _state.Flush();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to save the Tracker Sync queue.");
        }
    }

    /// <summary>
    /// Syncs one job to each of its trackers the user has on.
    /// </summary>
    /// <returns>The trackers that failed for a passing reason and get another try.</returns>
    private async Task<IReadOnlyList<string>> RunAsync(Job job, CancellationToken cancellationToken)
    {
        if (_users.GetUserByID(job.UserID) is not { } user)
            return [];
        var lanes = ActiveLanes(user).Where(l => job.Trackers is null || job.Trackers.Contains(l.ID)).ToList();
        if (lanes.Count is 0)
            return [];
        if (_metadata.GetShokoSeriesByID(job.SeriesID) is not { } series || _metadata.GetShokoEpisodeByID(job.EpisodeID) is not { } episode)
            return [];

        var snapshot = ShokoAdapter.BuildSnapshot(series, episode, user, _userData, job.Repeats, (seen, data) => _state.SeedPlay(user.LocalID, seen.LocalID, data.LastPlayedAt.HasValue, data.PlaybackCount));
        // The watch time is when the event came, so a queued or retried watch keeps the time it
        // happened; or the last played time when that is clearly older (an old watch reported
        // again). Shoko saves the time a moment before the event, rounded, hence the margin.
        snapshot = snapshot with { WatchedAt = snapshot.WatchedAt is { } played && played < job.EventAt - PlayedAtMargin ? played : job.EventAt };
        var retry = new List<string>();
        foreach (var lane in lanes)
        {
            var name = lane.Sync.Tracker.Name;
            void Note(string result) => _recent.Add(user.LocalID, new RecentSync(_time.GetUtcNow(), name, snapshot.SeriesName, snapshot.AnidbAnimeID, SyncService.EpisodeLabel(snapshot), result));
            try
            {
                var account = Live(lane, user, await lane.Account(user, cancellationToken).ConfigureAwait(false));
                IReadOnlyList<SyncResult> results;
                try
                {
                    results = await lane.Sync.SyncDetailedAsync(account, user.Username, snapshot, cancellationToken, Undone(user, lane, snapshot)).ConfigureAwait(false);
                }
                catch (TrackerAuthException) when (lane.ForceRefresh is not null)
                {
                    // One refresh and one more try; a second refusal is final.
                    account = Live(lane, user, await lane.ForceRefresh(user, cancellationToken).ConfigureAwait(false));
                    results = account is null ? [] : await lane.Sync.SyncDetailedAsync(account, user.Username, snapshot, cancellationToken, Undone(user, lane, snapshot)).ConfigureAwait(false);
                }

                var slot = snapshot.Scope is EpisodeScope.Special ? -1 : 0;
                if (results.Any(r => r.Outcome is SyncOutcome.NoTarget))
                {
                    // Tried again every few hours until the mapping file (or Shoko) has the entry.
                    _state.RecordMissed(job.UserID, lane.ID, job.SeriesID, slot, job.EpisodeID, job.EventAt, _time.GetUtcNow());
                }
                else if (results.Any(r => r.Outcome is not SyncOutcome.Inactive))
                {
                    if (job.Recheck)
                        _logger.LogInformation("{Tracker} entry found for {Series} (AniDB {AnidbID}) on another try; synced for user {UserID}.", name, snapshot.SeriesName, snapshot.AnidbAnimeID, job.UserID);
                    _state.ClearMissed(job.UserID, lane.ID, job.SeriesID, slot);
                }

                foreach (var result in results)
                {
                    if (result.Change is { } change)
                        Remember(new SentRecord(job.UserID, lane.ID, job.SeriesID, change, _time.GetUtcNow(), 0, snapshot.Scope));
                    // Kept on disk, so "Sync my history" never sends it again.
                    if (result is { Outcome: SyncOutcome.Sent, Change: { } sent })
                        _state.RecordSent(job.UserID, lane.ID, sent.MediaID, sent.After.Status, sent.After.Progress, _time.GetUtcNow());
                    // Another try that still finds nothing stays out of the recent syncs (it was listed once).
                    if (job.Recheck && result.Outcome is SyncOutcome.NoTarget)
                        continue;
                    Note(RecentSyncLog.Describe(result.Outcome) + (job.Recheck ? " (entry found on a later try)" : ""));
                }
            }
            catch (TrackerAuthException ex) when (lane.TokenRefused is not null)
            {
                _logger.LogWarning("{Tracker} sync for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
                RefuseToken(lane, user, ex.Message);
                Note("token refused: reconnect needed");
            }
            catch (TrackerException ex) when (ex.IsTransient && job.Attempt < MaxAttempts)
            {
                _logger.LogWarning("{Tracker} sync for user {UserID}, series {SeriesID} failed ({Message}); trying again in {Delay}.", name, job.UserID, job.SeriesID, ex.Message, RetryDelay * job.Attempt);
                retry.Add(lane.ID);
                Note($"failed, tried again in {(RetryDelay * job.Attempt).TotalMinutes:0} minutes: {ex.Message}");
            }
            catch (TrackerException ex)
            {
                _logger.LogWarning("{Tracker} sync for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
                Note($"failed: {ex.Message}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Tracker} sync for user {UserID}, series {SeriesID} failed.", name, job.UserID, job.SeriesID);
            }
        }

        return retry;
    }

    /// <summary>
    /// Undoes, on each tracker, the change sent for an unwatched episode, when
    /// the unwatch came within the user's undo window.
    /// </summary>
    /// <returns>The trackers that failed for a passing reason and get another try.</returns>
    private async Task<IReadOnlyList<string>> RunUndoAsync(Job job, CancellationToken cancellationToken)
    {
        if (_users.GetUserByID(job.UserID) is not { } user)
            return [];
        var lanes = ActiveLanes(user).Where(l => job.Trackers is null || job.Trackers.Contains(l.ID)).ToList();
        if (lanes.Count is 0)
            return [];
        if (_metadata.GetShokoEpisodeByID(job.EpisodeID) is not { } episode)
            return [];
        var seriesName = _metadata.GetShokoSeriesByID(job.SeriesID)?.Title ?? $"series {job.SeriesID}";
        var number = episode.EpisodeNumber;
        var scope = ShokoAdapter.ScopeOf(episode) ?? EpisodeScope.Regular;
        // Watched again since: the change stands, and undoing it late would take back the second watch.
        if (_userData.GetEpisodeUserData(episode, user).LastPlayedAt.HasValue)
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: it was watched again since; nothing is undone.", seriesName, number, user.Username);
            return [];
        }

        // Shoko's watched state as the undo leaves it; the undo sticks until it changes.
        var watchedState = _metadata.GetShokoSeriesByID(job.SeriesID) is { } series
            ? ShokoAdapter.BuildSnapshot(series, episode, user, _userData).WatchedState
            : null;

        var retry = new List<string>();
        foreach (var lane in lanes)
        {
            var name = lane.Sync.Tracker.Name;
            try
            {
                var account = await lane.Account(user, cancellationToken).ConfigureAwait(false);
                if (account is null)
                    continue;
                try
                {
                    await UndoOnLaneAsync(lane, account, user, job, seriesName, number, scope, watchedState, cancellationToken).ConfigureAwait(false);
                }
                catch (TrackerAuthException) when (lane.ForceRefresh is not null)
                {
                    account = await lane.ForceRefresh(user, cancellationToken).ConfigureAwait(false);
                    if (account is not null)
                        await UndoOnLaneAsync(lane, account, user, job, seriesName, number, scope, watchedState, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (TrackerAuthException ex) when (lane.TokenRefused is not null)
            {
                _logger.LogWarning("{Tracker} undo for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
                RefuseToken(lane, user, ex.Message);
            }
            catch (TrackerException ex) when (ex.IsTransient && job.Attempt < MaxAttempts)
            {
                _logger.LogWarning("{Tracker} undo for user {UserID}, series {SeriesID} failed ({Message}); trying again in {Delay}.", name, job.UserID, job.SeriesID, ex.Message, RetryDelay * job.Attempt);
                retry.Add(lane.ID);
            }
            catch (TrackerException ex)
            {
                _logger.LogWarning("{Tracker} undo for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Tracker} undo for user {UserID}, series {SeriesID} failed.", name, job.UserID, job.SeriesID);
            }
        }

        return retry;
    }

    private async Task UndoOnLaneAsync(TrackerLane lane, TrackerAccount account, IUser user, Job job, string seriesName, int number, EpisodeScope scope, string? watchedState, CancellationToken cancellationToken)
    {
        var name = lane.Sync.Tracker.Name;
        if (_metadata.GetShokoSeriesByID(job.SeriesID) is { } excludedSeries && account.Excluded.Contains(excludedSeries.AnidbAnimeID))
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: the series is on their never-sync list; nothing changed on {Tracker}.", seriesName, number, user.Username, name);
            return;
        }

        if (account.UndoWindow <= TimeSpan.Zero)
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: the {Tracker} undo window is off; nothing changed.", seriesName, number, user.Username, name);
            return;
        }

        // Per entry, the latest change that carried this episode.
        List<SentRecord> found;
        lock (_sentLock)
        {
            Prune();
            found = [.. _sent
                .Where(r => r.UserID == job.UserID && r.Tracker == lane.ID && r.SeriesID == job.SeriesID && r.Scope == scope && r.Change.Episodes.Contains(number))
                .GroupBy(r => r.Change.MediaID)
                .Select(g => g.MaxBy(r => r.Sequence)!)];
        }

        if (found.Count is 0)
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: the plugin sent nothing to {Tracker} for it recently; nothing changed.", seriesName, number, user.Username, name);
            return;
        }

        foreach (var record in found)
        {
            var age = job.EventAt - record.SentAt;
            if (age > account.UndoWindow)
            {
                _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: the {Tracker} change was sent {Age:0} minutes before, outside the {Window:0}-minute undo window; nothing changed.", seriesName, number, user.Username, name, age.TotalMinutes, account.UndoWindow.TotalMinutes);
                continue;
            }

            if (record.Change.DryRun && !account.DryRun)
            {
                _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: its {Tracker} change was only a dry run, so there is nothing to undo.", seriesName, number, user.Username, name);
                continue;
            }

            var what = record.Change.Prior is null ? "delete the list entry it added" : $"put the entry back to {record.Change.Prior.Describe()}";
            if (account.DryRun)
            {
                _logger.LogInformation("Dry run for {User}: {Series} episode {Episode} was unwatched; would undo the {Tracker} change to {MediaID} and {What}.", user.Username, seriesName, number, name, record.Change.MediaID, what);
                continue;
            }

            // The entry should still show what the plugin set last; the undo also discards the later changes built on it.
            List<SentRecord> laterOrSame;
            lock (_sentLock)
                laterOrSame = [.. _sent.Where(r => r.UserID == job.UserID && r.Tracker == lane.ID && r.Change.MediaID == record.Change.MediaID && r.Sequence >= record.Sequence)];
            var last = laterOrSame.Where(r => !r.Change.DryRun).MaxBy(r => r.Sequence) ?? record;
            var outcome = await lane.Sync.UndoAsync(account, user.Username, seriesName, number, record.Change, last.Change.After, cancellationToken).ConfigureAwait(false);
            if (outcome is SyncOutcome.Undone && watchedState is not null)
                _state.RecordUndo(job.UserID, lane.ID, record.Change.MediaID, last.Change.After.Progress, watchedState, _time.GetUtcNow());
            if (outcome is SyncOutcome.Undone or SyncOutcome.LeftAlone or SyncOutcome.UpToDate or SyncOutcome.NotOnTracker)
            {
                lock (_sentLock)
                    _sent.RemoveAll(r => laterOrSame.Contains(r));
            }
        }
    }

    private void RefuseToken(TrackerLane lane, IUser user, string reason)
    {
        try
        {
            lane.TokenRefused!(user, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to mark {Tracker} disconnected for {User}.", lane.Sync.Tracker.Name, user.Username);
        }
    }

    private Func<int, int?> Undone(IUser user, TrackerLane lane, SeriesSnapshot snapshot)
        => mediaID => _state.ActiveUndo(user.LocalID, lane.ID, mediaID, snapshot.WatchedState, _time.GetUtcNow());

    /// <summary>
    /// The account with its "live since"; a dry run needs none.
    /// </summary>
    private TrackerAccount? Live(TrackerLane lane, IUser user, TrackerAccount? account)
        => account is { DryRun: false } ? account with { LiveSince = MarkLive(lane, user, _time.GetUtcNow()) } : account;

    private DateTimeOffset? MarkLive(TrackerLane lane, IUser user, DateTimeOffset now)
    {
        if (lane.MarkLive is null)
            return null;
        try
        {
            return lane.MarkLive(user, now);
        }
        catch (Exception ex)
        {
            // Unknown: treat everything queued so far as from before.
            _logger.LogWarning(ex, "Unable to record when {Tracker} went live for {User}.", lane.Sync.Tracker.Name, user.Username);
            return now;
        }
    }

    private void Remember(SentRecord record)
    {
        lock (_sentLock)
        {
            Prune();
            _sent.Add(record with { Sequence = ++_sentSequence });
        }
    }

    // Under _sentLock.
    private void Prune()
    {
        var oldest = _time.GetUtcNow() - SentChangeLifetime;
        _sent.RemoveAll(r => r.SentAt < oldest);
    }

    /// <summary>The changes kept for undo.</summary>
    internal int SentCount
    {
        get
        {
            lock (_sentLock)
                return _sent.Count;
        }
    }

    private List<TrackerLane> ActiveLanes(IUser user)
    {
        var result = new List<TrackerLane>();
        foreach (var lane in _lanes)
        {
            try
            {
                if (lane.IsActive(user))
                    result.Add(lane);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unable to read the {Tracker} settings of {User}.", lane.Sync.Tracker.Name, user.Username);
            }
        }

        return result;
    }

    // Trackers: the trackers still to sync; null for all. EventAt: when the (latest) event came.
    // Repeats: the Shoko episodes whose save in this batch was a rewatch.
    internal sealed record Job(int UserID, int SeriesID, int EpisodeID, DateTimeOffset Due, int Attempt, ImmutableHashSet<string>? Trackers, DateTimeOffset EventAt, bool Undo = false, ImmutableHashSet<int>? Repeats = null, bool Recheck = false);

    private sealed record SentRecord(int UserID, string Tracker, int SeriesID, SentChange Change, DateTimeOffset SentAt, long Sequence, EpisodeScope Scope = EpisodeScope.Regular);

    /// <summary>
    /// Settings read through a function; a change is applied to the loaded
    /// object (tests hand in one they keep).
    /// </summary>
    private sealed class FuncSettingsStore(Func<IUser, TrackerSyncUserConfiguration?> load) : IUserSettingsStore
    {
        public TrackerSyncUserConfiguration Load(IUser user) => load(user) ?? new TrackerSyncUserConfiguration();

        public void Update(IUser user, Action<TrackerSyncUserConfiguration> change)
        {
            if (load(user) is { } settings)
                change(settings);
        }
    }
}
