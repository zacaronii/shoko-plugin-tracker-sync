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
/// tracker only, with growing waits for up to <see cref="RetryLifetime"/>;
/// nothing is ever thrown back into Shoko.
/// </summary>
/// <remarks>
/// <para>A job keeps every episode still waiting, since the episodes of one
/// series may belong to different entries on a tracker. A new watch joins the
/// episodes waiting for another try, and an episode leaves the job, tracker
/// by tracker, once its entry was seen to.</para>
/// <para>A watch from before a tracker went live (its "live since") is never
/// sent live, including one still waiting in the queue or being retried.</para>
/// <para>An unwatch undoes the change the plugin sent for that episode, when
/// it comes within the user's undo window for the tracker. The sent changes
/// are kept in memory for a few hours, so a restart forgets them.</para>
/// <para>Jobs still waiting, or waiting for a retry, are saved to the
/// plugin's data folder (each second when they changed, after each job, and
/// on stop) and picked up again on start, so a restart does not drop a
/// watch; a job cut off by the stop is among them.</para>
/// </remarks>
public sealed class SyncQueue : BackgroundService
{
    /// <summary>How often a job that failed in a way the plugin does not know is tried.</summary>
    internal const int MaxAttempts = 3;

    /// <summary>The wait before the second try; it doubles with each further one, up to <see cref="MaxRetryDelay"/>.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    /// <summary>The longest wait between two tries.</summary>
    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(3);

    /// <summary>How long after a watch it is still tried again.</summary>
    internal static readonly TimeSpan RetryLifetime = TimeSpan.FromDays(7);

    /// <summary>How long after an unwatch its undo is still tried again: as long as the sent change is kept.</summary>
    internal static readonly TimeSpan UndoRetryLifetime = TimeSpan.FromHours(2);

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

    // The job being run, which is in no list meanwhile; saved with the others.
    private volatile RunningJob? _running;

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
            Enqueue((saved.UserID, saved.SeriesID, saved.Slot), Job.Load(saved));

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
                var undo = new Job(e.User.LocalID, e.Episode.ShokoSeriesID, Waiting(e.Episode.LocalID, now), now, 1, Undo: true);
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
            Enqueue(key, new Job(e.User.LocalID, e.Episode.ShokoSeriesID, Waiting(e.Episode.LocalID, now), due, 1, Repeats: rewatch ? [e.Episode.LocalID] : []));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to queue a sync.");
        }
    }

    private static ImmutableDictionary<int, WaitingEpisode> Waiting(int episodeID, DateTimeOffset eventAt, ImmutableHashSet<string>? trackers = null)
        => ImmutableDictionary<int, WaitingEpisode>.Empty.Add(episodeID, new(eventAt, trackers));

    /// <summary>
    /// Adds a job; the episodes and rewatches of one already waiting under
    /// the same key stay in it.
    /// </summary>
    private void Enqueue((int UserID, int SeriesID, int UndoEpisodeID) key, Job job)
    {
        _pending.AddOrUpdate(key, job, (_, earlier) => earlier.JoinedBy(job));
        Interlocked.Increment(ref _jobsVersion);
    }

    /// <summary>
    /// Puts a job that was run back; a newer one that came in meanwhile
    /// keeps its due time and takes the episodes along.
    /// </summary>
    private void PutBack((int UserID, int SeriesID, int UndoEpisodeID) key, Job job)
    {
        if (job.Undo)
            _pending.TryAdd(key, job);
        else
            _pending.AddOrUpdate(key, job, (_, newer) => job.JoinedBy(newer));
        Interlocked.Increment(ref _jobsVersion);
    }

    /// <summary>The wait after a failed attempt: 5, 10, 20 minutes and so on, up to <see cref="MaxRetryDelay"/>.</summary>
    internal static TimeSpan RetryWait(int attempt)
    {
        var wait = RetryDelay * Math.Pow(2, Math.Clamp(attempt - 1, 0, 16));
        return wait > MaxRetryDelay ? MaxRetryDelay : wait;
    }

    /// <summary>
    /// Runs every job that is due, one after another.
    /// </summary>
    internal async Task ProcessDueAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        QueueDueRechecks(now);
        // Trackers that did not answer at all in this round: the other jobs wait for the next one, and do not hold up the other tracker.
        var down = new Dictionary<string, string>();
        var due = _pending.Where(p => p.Value.Due <= now).OrderBy(p => p.Value.Due).ToList();
        foreach (var (key, job) in due)
        {
            // Set first, so a save in between finds the job in one place or the other.
            _running = new(key, job);
            // Skip it when a newer event replaced it in the meantime.
            if (!_pending.TryRemove(new KeyValuePair<(int, int, int), Job>(key, job)))
            {
                _running = null;
                continue;
            }

            Interlocked.Increment(ref _jobsVersion);
            // What the run did not get to, or has to try again.
            var left = new LeftOver(job);
            try
            {
                if (job.Undo)
                    await RunUndoAsync(job, left, cancellationToken).ConfigureAwait(false);
                else
                    await RunAsync(job, key.UndoEpisodeID, left, down, cancellationToken).ConfigureAwait(false);
                if (left.Job is { } again)
                    PutBack(key, again with { Due = _time.GetUtcNow() + RetryWait(left.Waited ? 1 : job.Attempt), Attempt = left.Waited ? Math.Max(2, job.Attempt) : job.Attempt + 1 });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shoko is stopping: the rest is done after the restart.
                if (left.Job is { } rest)
                    PutBack(key, rest);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sync for user {UserID}, series {SeriesID} failed.", job.UserID, job.SeriesID);
            }
            finally
            {
                _running = null;
                Interlocked.Increment(ref _jobsVersion);
            }

            SaveState();
        }

        SaveState();
    }

    /// <summary>
    /// Queues another try of each watch that found no entry and is due
    /// (<see cref="PluginStateStore.MissedRecheckInterval"/>), for its tracker
    /// only. It runs the normal sync, which reads the mapping file as it is
    /// now (downloaded again once a day), so a mapping added since is used.
    /// The run takes every episode of the series that missed along, as does a
    /// watch of the series already waiting.
    /// </summary>
    private void QueueDueRechecks(DateTimeOffset now)
    {
        if (now < _nextRecheckScan)
            return;
        _nextRecheckScan = now + TimeSpan.FromMinutes(1);
        // A series that missed on both trackers is one job for both.
        foreach (var series in _state.TakeDueMissed(now).GroupBy(m => (m.UserID, m.SeriesID, m.Slot)))
        {
            var job = series
                .Select(m => new Job(m.UserID, m.SeriesID, Waiting(m.EpisodeID, m.EventAt, [m.Tracker]), now, 1, Recheck: true))
                .Aggregate((first, next) => first.JoinedBy(next));
            if (_pending.TryAdd(series.Key, job))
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
                var jobs = _pending.Select(p => p.Value.Save(p.Key.UndoEpisodeID)).ToList();
                if (_running is { } running)
                    jobs.Insert(0, running.Job.Save(running.Key.UndoEpisodeID));
                _state.SetJobs(jobs);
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
    /// <param name="job">The job.</param>
    /// <param name="slot">The queue key's third part: regular episodes or specials.</param>
    /// <param name="left">Told what is done; keeps what failed for a passing reason and gets another try.</param>
    /// <param name="down">The trackers that did not answer in this round, and what they failed with.</param>
    /// <param name="cancellationToken">Stops the run.</param>
    private async Task RunAsync(Job job, int slot, LeftOver left, Dictionary<string, string> down, CancellationToken cancellationToken)
    {
        if (_users.GetUserByID(job.UserID) is not { } user || _metadata.GetShokoSeriesByID(job.SeriesID) is not { } series)
        {
            left.Clear();
            return;
        }

        var lanes = ActiveLanes(user).Where(l => job.Episodes.Values.Any(e => e.IsFor(l.ID))).ToList();
        left.OnlyFor(lanes.Select(l => l.ID));
        if (lanes.Count is 0 || job.Episodes.Keys.Select(_metadata.GetShokoEpisodeByID).FirstOrDefault(e => e is not null) is not { } any)
        {
            left.Clear();
            return;
        }

        var watched = ShokoAdapter.BuildSnapshot(series, any, user, _userData, job.Repeats, (seen, data) => _state.SeedPlay(user.LocalID, seen.LocalID, data.LastPlayedAt.HasValue, data.PlaybackCount));
        foreach (var lane in lanes)
        {
            var name = lane.Sync.Tracker.Name;
            void Note(int episode, string result) => _recent.Add(user.LocalID, new RecentSync(_time.GetUtcNow(), name, watched.SeriesName, watched.AnidbAnimeID, SyncService.EpisodeLabel(watched.Scope, episode), result));

            // The episodes still to see to on this tracker, by number; those that found no entry before go along.
            var own = job.Episodes.Where(e => e.Value.IsFor(lane.ID)).ToDictionary(e => e.Key, e => e.Value.EventAt);
            var open = new Dictionary<int, (int EpisodeID, DateTimeOffset EventAt)>();
            foreach (var (id, eventAt) in _state.MissedEpisodes(job.UserID, lane.ID, job.SeriesID, slot).Where(m => !own.ContainsKey(m.Key)).Concat(own))
            {
                // An episode unwatched since (or gone from Shoko) has nothing left to send.
                if (_metadata.GetShokoEpisodeByID(id) is { } episode && watched.Watched.ContainsKey(episode.EpisodeNumber))
                    open[episode.EpisodeNumber] = (id, eventAt);
                else
                    left.Finish(id, lane.ID);
            }

            if (open.Count is 0)
            {
                _logger.LogDebug("Nothing to sync to {Tracker} for user {UserID}, series {SeriesID}: the episodes were unwatched again.", name, job.UserID, job.SeriesID);
                _state.ClearMissed(job.UserID, lane.ID, job.SeriesID, slot);
                continue;
            }

            var gathered = watched with
            {
                Gathered = open.ToDictionary(e => e.Key, e => WatchedAt(watched.Watched[e.Key], e.Value.EventAt)),
                Rewatched = open.Where(e => own.ContainsKey(e.Value.EpisodeID) && watched.Rewatched.Contains(e.Key)).Select(e => e.Key).ToHashSet(),
            };
            var latest = gathered.For(open.Keys).TriggerEpisodeNumber;
            if (down.TryGetValue(lane.ID, out var why))
            {
                _logger.LogDebug("{Tracker} sync for user {UserID}, series {SeriesID} waits: {Message}", name, job.UserID, job.SeriesID, why);
                if (job.Attempt is 1)
                    Note(latest, $"failed, tried again in {RetryDelay.TotalMinutes:0} minutes: {why}");
                left.Wait();
                continue;
            }

            var stillMissed = new HashSet<int>();
            void Done(SyncResult result)
            {
                if (result.Change is { } change)
                    Remember(new SentRecord(job.UserID, lane.ID, job.SeriesID, change, _time.GetUtcNow(), 0, watched.Scope));
                // Kept on disk, so "Sync my history" never sends it again.
                if (result is { Outcome: SyncOutcome.Sent, Change: { } sent })
                    _state.RecordSent(job.UserID, lane.ID, sent.MediaID, sent.After.Status, sent.After.Progress, _time.GetUtcNow());

                var isNew = false;
                foreach (var number in result.Finished)
                {
                    if (!open.Remove(number, out var episode))
                        continue;
                    isNew |= own.ContainsKey(episode.EpisodeID);
                    left.Finish(episode.EpisodeID, lane.ID);
                    if (result.Outcome is not SyncOutcome.NoTarget)
                        continue;
                    // Tried again every few hours until the mapping file (or Shoko) has the entry.
                    _state.RecordMissed(job.UserID, lane.ID, job.SeriesID, slot, episode.EpisodeID, episode.EventAt, _time.GetUtcNow());
                    stillMissed.Add(episode.EpisodeID);
                }

                // Another try that still finds nothing stays out of the recent syncs (it was listed once).
                if (result.Outcome is SyncOutcome.NoTarget && (job.Recheck || !isNew))
                    return;
                Note(result.Episode, RecentSyncLog.Describe(result.Outcome) + (job.Recheck ? " (entry found on a later try)" : ""));
            }

            async Task<IReadOnlyList<SyncResult>> SyncAsync(TrackerAccount? account)
                => await lane.Sync.SyncDetailedAsync(account, user.Username, gathered.For(open.Keys), cancellationToken, Memory(user, lane, watched.WatchedState, Done)).ConfigureAwait(false);

            try
            {
                var account = Live(lane, user, await lane.Account(user, cancellationToken).ConfigureAwait(false));
                IReadOnlyList<SyncResult> results;
                try
                {
                    results = await SyncAsync(account).ConfigureAwait(false);
                }
                catch (TrackerAuthException) when (lane.ForceRefresh is not null)
                {
                    // One refresh and one more try.
                    account = Live(lane, user, await lane.ForceRefresh(user, cancellationToken).ConfigureAwait(false));
                    results = account is null ? [] : await SyncAsync(account).ConfigureAwait(false);
                }

                if (results.Any(r => r.Outcome is not SyncOutcome.Inactive))
                {
                    if (job.Recheck && results.Any(r => r.Outcome is not SyncOutcome.NoTarget))
                        _logger.LogInformation("{Tracker} entry found for {Series} (AniDB {AnidbID}) on another try; synced for user {UserID}.", name, watched.SeriesName, watched.AnidbAnimeID, job.UserID);
                    _state.ClearMissed(job.UserID, lane.ID, job.SeriesID, slot, stillMissed);
                }

                left.Finish(lane.ID);
            }
            catch (TrackerAuthException ex) when (lane.TokenRefused is not null)
            {
                _logger.LogWarning("{Tracker} sync for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
                RefuseToken(lane, user, ex.Message);
                Note(latest, "token refused: reconnect needed");
                left.Finish(lane.ID);
            }
            // A token refused right after a refresh that worked is the tracker's trouble, not the user's.
            catch (TrackerException ex) when (ex.IsTransient || ex is TrackerAuthException && lane.ForceRefresh is not null)
            {
                if (ex.TrackerDown)
                    down[lane.ID] = ex.Message;
                left.GiveUpBefore(_time.GetUtcNow() - RetryLifetime, lane.ID);
                if (left.Has(lane.ID))
                {
                    _logger.LogWarning("{Tracker} sync for user {UserID}, series {SeriesID} failed ({Message}); trying again in {Delay}.", name, job.UserID, job.SeriesID, ex.Message, RetryWait(job.Attempt));
                    // Listed once, not once per try.
                    if (job.Attempt is 1)
                        Note(latest, $"failed, tried again in {RetryWait(job.Attempt).TotalMinutes:0} minutes: {ex.Message}");
                }
                else
                {
                    _logger.LogWarning("{Tracker} sync for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
                    Note(latest, $"failed: {ex.Message}");
                }
            }
            catch (TrackerException ex)
            {
                _logger.LogWarning("{Tracker} sync for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
                Note(latest, $"failed: {ex.Message}");
                left.Finish(lane.ID);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Tracker} sync for user {UserID}, series {SeriesID} failed.", name, job.UserID, job.SeriesID);
                if (job.Attempt >= MaxAttempts)
                    left.Finish(lane.ID);
            }
        }
    }

    /// <summary>
    /// When an episode was watched: when the event came, so a queued or
    /// retried watch keeps the time it happened; or the last played time when
    /// that is clearly older (an old watch reported again). Shoko saves the
    /// time a moment before the event, rounded, hence the margin.
    /// </summary>
    private static DateTimeOffset? WatchedAt(DateTime? lastPlayed, DateTimeOffset eventAt)
        => ShokoAdapter.ToUtc(lastPlayed) is { } played && played < eventAt - PlayedAtMargin ? played : eventAt;

    /// <summary>
    /// Undoes, on each tracker, the change sent for an unwatched episode, when
    /// the unwatch came within the user's undo window.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="left">Told what is done; keeps the trackers that failed for a passing reason and get another try.</param>
    /// <param name="cancellationToken">Stops the undo.</param>
    private async Task RunUndoAsync(Job job, LeftOver left, CancellationToken cancellationToken)
    {
        if (_users.GetUserByID(job.UserID) is not { } user || _metadata.GetShokoEpisodeByID(job.EpisodeID) is not { } episode)
        {
            left.Clear();
            return;
        }

        var lanes = ActiveLanes(user).Where(l => job.Episodes.Values.Any(e => e.IsFor(l.ID))).ToList();
        left.OnlyFor(lanes.Select(l => l.ID));
        var seriesName = _metadata.GetShokoSeriesByID(job.SeriesID)?.Title ?? $"series {job.SeriesID}";
        var number = episode.EpisodeNumber;
        var scope = ShokoAdapter.ScopeOf(episode) ?? EpisodeScope.Regular;
        // Watched again since: the change stands, and undoing it late would take back the second watch.
        if (_userData.GetEpisodeUserData(episode, user).LastPlayedAt.HasValue)
        {
            _logger.LogInformation("Unwatch of {Series} episode {Episode} for {User}: it was watched again since; nothing is undone.", seriesName, number, user.Username);
            left.Clear();
            return;
        }

        // Shoko's watched state as the undo leaves it; the undo sticks until it changes.
        var now = _metadata.GetShokoSeriesByID(job.SeriesID) is { } series
            ? ShokoAdapter.BuildSnapshot(series, episode, user, _userData)
            : null;

        foreach (var lane in lanes)
        {
            var name = lane.Sync.Tracker.Name;
            try
            {
                var account = await lane.Account(user, cancellationToken).ConfigureAwait(false);
                if (account is null)
                {
                    left.Finish(lane.ID);
                    continue;
                }

                try
                {
                    await UndoOnLaneAsync(lane, account, user, job, seriesName, number, scope, now, cancellationToken).ConfigureAwait(false);
                }
                catch (TrackerAuthException) when (lane.ForceRefresh is not null)
                {
                    account = await lane.ForceRefresh(user, cancellationToken).ConfigureAwait(false);
                    if (account is not null)
                        await UndoOnLaneAsync(lane, account, user, job, seriesName, number, scope, now, cancellationToken).ConfigureAwait(false);
                }

                left.Finish(lane.ID);
            }
            catch (TrackerAuthException ex) when (lane.TokenRefused is not null)
            {
                _logger.LogWarning("{Tracker} undo for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
                RefuseToken(lane, user, ex.Message);
                left.Finish(lane.ID);
            }
            catch (TrackerException ex) when (ex.IsTransient && _time.GetUtcNow() - job.EventAt < UndoRetryLifetime)
            {
                _logger.LogWarning("{Tracker} undo for user {UserID}, series {SeriesID} failed ({Message}); trying again in {Delay}.", name, job.UserID, job.SeriesID, ex.Message, RetryWait(job.Attempt));
            }
            catch (TrackerException ex)
            {
                _logger.LogWarning("{Tracker} undo for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
                left.Finish(lane.ID);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Tracker} undo for user {UserID}, series {SeriesID} failed.", name, job.UserID, job.SeriesID);
                left.Finish(lane.ID);
            }
        }
    }

    private async Task UndoOnLaneAsync(TrackerLane lane, TrackerAccount account, IUser user, Job job, string seriesName, int number, EpisodeScope scope, SeriesSnapshot? now, CancellationToken cancellationToken)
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

            var what = SyncService.KeptAfterUndo(record.Change, record.Change.After, now) is { } kept ? $"put the entry back to {kept.Describe()}" : record.Change.Prior is null ? "delete the list entry it added" : $"put the entry back to {record.Change.Prior.Describe()}";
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
            var (outcome, left) = await lane.Sync.UndoAsync(account, user.Username, seriesName, number, record.Change, last.Change.After, now, cancellationToken).ConfigureAwait(false);
            if (outcome is SyncOutcome.Undone && now is not null)
                _state.RecordUndo(job.UserID, lane.ID, record.Change.MediaID, last.Change.After.Progress, now.WatchedState, _time.GetUtcNow());
            if (outcome is SyncOutcome.Undone or SyncOutcome.LeftAlone or SyncOutcome.UpToDate or SyncOutcome.NotOnTracker)
            {
                lock (_sentLock)
                    _sent.RemoveAll(r => laterOrSame.Contains(r));
                if (left is not null)
                    Remember(record with { Change = left });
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

    private SyncMemory Memory(IUser user, TrackerLane lane, string watchedState, Action<SyncResult> done) => new(
        Undone: mediaID => _state.ActiveUndo(user.LocalID, lane.ID, mediaID, watchedState, _time.GetUtcNow()),
        CountedRewatch: (mediaID, watchedAt) => _state.CountedRewatch(user.LocalID, lane.ID, mediaID, watchedAt),
        CountRewatch: (mediaID, watchedAt, count) => _state.RecordRewatch(user.LocalID, lane.ID, mediaID, watchedAt, count),
        Done: done);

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

    /// <summary>
    /// An episode waiting in a job.
    /// </summary>
    /// <param name="EventAt">When its (latest) event came.</param>
    /// <param name="Trackers">The trackers still to sync it to; <c>null</c> for all.</param>
    internal sealed record WaitingEpisode(DateTimeOffset EventAt, ImmutableHashSet<string>? Trackers = null)
    {
        public bool IsFor(string tracker) => Trackers is null || Trackers.Contains(tracker);
    }

    // Episodes: the Shoko episodes still to sync (for an undo: the unwatched one).
    // Repeats: those of them whose save was a rewatch.
    internal sealed record Job(int UserID, int SeriesID, ImmutableDictionary<int, WaitingEpisode> Episodes, DateTimeOffset Due, int Attempt, bool Undo = false, ImmutableHashSet<int>? Repeats = null, bool Recheck = false)
    {
        private KeyValuePair<int, WaitingEpisode> Latest => Episodes.OrderBy(e => e.Value.EventAt).ThenBy(e => e.Key).Last();

        /// <summary>The episode with the latest event.</summary>
        public int EpisodeID => Latest.Key;

        /// <summary>When the latest event came.</summary>
        public DateTimeOffset EventAt => Latest.Value.EventAt;

        /// <summary>The newer job, with the episodes still waiting in this one.</summary>
        public Job JoinedBy(Job newer)
        {
            var episodes = Episodes;
            foreach (var (id, episode) in newer.Episodes)
            {
                episodes = episodes.SetItem(id, !Episodes.TryGetValue(id, out var waiting)
                    ? episode
                    : new(waiting.EventAt > episode.EventAt ? waiting.EventAt : episode.EventAt, waiting.Trackers is null || episode.Trackers is null ? null : waiting.Trackers.Union(episode.Trackers)));
            }

            // An episode's latest save says whether it is a rewatch.
            return newer with { Episodes = episodes, Repeats = (Repeats ?? []).Except(newer.Episodes.Keys).Union(newer.Repeats ?? []), Recheck = Recheck && newer.Recheck };
        }

        public SavedJob Save(int slot)
        {
            static List<string>? Names(WaitingEpisode episode) => episode.Trackers is null ? null : [.. episode.Trackers];
            var (latestID, latest) = Latest;
            return new SavedJob
            {
                UserID = UserID,
                SeriesID = SeriesID,
                EpisodeID = latestID,
                Slot = slot,
                Due = Due,
                Attempt = Attempt,
                Trackers = Names(latest),
                EventAt = latest.EventAt,
                Undo = Undo,
                Repeats = Repeats is null ? null : [.. Repeats],
                Recheck = Recheck,
                Earlier = Episodes.Count > 1 ? [.. Episodes.Where(e => e.Key != latestID).Select(e => new SavedEpisode { EpisodeID = e.Key, EventAt = e.Value.EventAt, Trackers = Names(e.Value) })] : null,
            };
        }

        public static Job Load(SavedJob saved)
        {
            var latest = new WaitingEpisode(saved.EventAt, saved.Trackers is null ? null : [.. saved.Trackers]);
            var episodes = ImmutableDictionary.CreateBuilder<int, WaitingEpisode>();
            // Files from 0.6.0 and before name only the latest episode and the rewatched ones.
            foreach (var id in saved.Repeats ?? [])
                episodes[id] = latest;
            foreach (var earlier in saved.Earlier ?? [])
                episodes[earlier.EpisodeID] = new(earlier.EventAt, earlier.Trackers is null ? null : [.. earlier.Trackers]);
            episodes[saved.EpisodeID] = latest;
            return new Job(saved.UserID, saved.SeriesID, episodes.ToImmutable(), saved.Due, Math.Max(1, saved.Attempt), saved.Undo, saved.Repeats is null ? null : [.. saved.Repeats], saved.Recheck);
        }
    }

    private sealed record RunningJob((int UserID, int SeriesID, int UndoEpisodeID) Key, Job Job);

    /// <summary>
    /// What a run of a job has not finished yet: the episodes, each with the
    /// trackers still to see to.
    /// </summary>
    private sealed class LeftOver(Job job)
    {
        private readonly Dictionary<int, WaitingEpisode> _episodes = job.Episodes.ToDictionary();

        /// <summary>Whether it only waited for a tracker that is down, without being tried itself.</summary>
        public bool Waited { get; private set; }

        /// <summary>The job with what is left; <c>null</c> when it is done.</summary>
        public Job? Job => _episodes.Count is 0 ? null : job with { Episodes = _episodes.ToImmutableDictionary(), Repeats = job.Repeats?.Intersect(_episodes.Keys) };

        public bool Has(string tracker) => _episodes.Values.Any(e => e.IsFor(tracker));

        public void Wait() => Waited = true;

        public void Clear() => _episodes.Clear();

        /// <summary>Names the trackers to see to; the others are not for this user.</summary>
        public void OnlyFor(IEnumerable<string> trackers)
        {
            var names = trackers.ToImmutableHashSet();
            foreach (var (id, episode) in _episodes.ToList())
                Set(id, episode.Trackers is null ? names : episode.Trackers.Intersect(names));
        }

        public void Finish(int episodeID, string tracker)
        {
            if (_episodes.TryGetValue(episodeID, out var episode))
                Set(episodeID, episode.Trackers!.Remove(tracker));
        }

        public void Finish(string tracker)
        {
            foreach (var id in _episodes.Keys.ToList())
                Finish(id, tracker);
        }

        public void GiveUpBefore(DateTimeOffset oldest, string tracker)
        {
            foreach (var (id, episode) in _episodes.Where(e => e.Value.EventAt <= oldest).ToList())
                Finish(id, tracker);
        }

        private void Set(int episodeID, ImmutableHashSet<string> trackers)
        {
            if (trackers.Count is 0)
                _episodes.Remove(episodeID);
            else
                _episodes[episodeID] = _episodes[episodeID] with { Trackers = trackers };
        }
    }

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
