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
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.AnilistSync;

/// <summary>
/// One tracker as the queue sees it: its sync, whether a user has it on, and
/// the user's account on it.
/// </summary>
/// <param name="Sync">Syncs to the tracker.</param>
/// <param name="IsActive">Whether the user has the tracker on, with a token.</param>
/// <param name="Account">The user's account, with a usable token; <c>null</c> when they have none.</param>
/// <param name="ForceRefresh">Gets a new token after the tracker refused one; <c>null</c> when the tracker cannot refresh.</param>
public sealed record TrackerLane(
    SyncService Sync,
    Func<IUser, bool> IsActive,
    Func<IUser, CancellationToken, Task<TrackerAccount?>> Account,
    Func<IUser, CancellationToken, Task<TrackerAccount?>>? ForceRefresh = null
)
{
    /// <summary>The tracker's ID.</summary>
    public string ID => Sync.Tracker.ID;
}

/// <summary>
/// The trackers, in the order they are synced.
/// </summary>
/// <param name="Lanes">One per tracker.</param>
public sealed record TrackerLanes(IReadOnlyList<TrackerLane> Lanes);

/// <summary>
/// Listens for Shoko users watching episodes, gathers the events of one
/// series for a few seconds, then syncs it to each tracker the user has on.
/// Failures are logged and, when they may pass, tried again later for that
/// tracker only; nothing is ever thrown back into Shoko.
/// </summary>
public sealed class SyncQueue : BackgroundService
{
    internal const int MaxAttempts = 3;

    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    private readonly IUserDataService _userData;

    private readonly IUserService _users;

    private readonly IMetadataService _metadata;

    private readonly Func<AnilistSyncConfiguration> _config;

    private readonly IReadOnlyList<TrackerLane> _lanes;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<(int UserID, int SeriesID), Job> _pending = new();

    /// <summary>
    /// Constructed by Shoko through dependency injection.
    /// </summary>
    public SyncQueue(
        IUserDataService userData,
        IUserService users,
        IMetadataService metadata,
        ConfigurationProvider<AnilistSyncConfiguration> configurationProvider,
        TrackerLanes lanes,
        ILogger<SyncQueue> logger
    ) : this(userData, users, metadata, () => configurationProvider.Load(), lanes.Lanes, TimeProvider.System, logger) { }

    /// <summary>
    /// A queue with AniList only, read from the user's own settings and the
    /// plugin's accounts list.
    /// </summary>
    internal SyncQueue(
        IUserDataService userData,
        IUserService users,
        IMetadataService metadata,
        Func<IUser, AnilistSyncUserConfiguration?> ownSettings,
        Func<AnilistSyncConfiguration> config,
        SyncService sync,
        TimeProvider time,
        ILogger logger
    ) : this(userData, users, metadata, config, [AnilistLane(sync, ownSettings, config, logger)], time, logger) { }

    internal SyncQueue(
        IUserDataService userData,
        IUserService users,
        IMetadataService metadata,
        Func<AnilistSyncConfiguration> config,
        IReadOnlyList<TrackerLane> lanes,
        TimeProvider time,
        ILogger logger
    )
    {
        _userData = userData;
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
    public static TrackerLane AnilistLane(SyncService sync, Func<IUser, AnilistSyncUserConfiguration?> ownSettings, Func<AnilistSyncConfiguration> config, ILogger logger)
    {
        AnilistUserSettings? Settings(IUser user)
        {
            AnilistSyncUserConfiguration? own = null;
            try
            {
                own = ownSettings(user);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Unable to read the AniList Sync user configuration of {User}.", user.Username);
            }

            return ShokoAdapter.ResolveSettings(user.Username, own, config());
        }

        return new TrackerLane(
            sync,
            user => Settings(user) is { IsActive: true },
            (user, _) => Task.FromResult(Settings(user) is { IsActive: true } s ? new TrackerAccount(s.AccessToken!, s.DryRun, s.SyncRewatches) : null)
        );
    }

    /// <summary>
    /// The MyAnimeList lane, with token refresh.
    /// </summary>
    public static TrackerLane MalLane(SyncService sync, MalAccountSource accounts)
        => new(sync, accounts.IsActive, accounts.GetAccountAsync, accounts.ForceRefreshAsync);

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
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _userData.EpisodeUserDataSaved -= OnEpisodeUserDataSaved;
        return base.StopAsync(cancellationToken);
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
            if (!ShokoAdapter.IsWatchEvent(e))
                return;
            var active = ActiveLanes(e.User);
            if (active.Count is 0)
                return;

            var due = _time.GetUtcNow() + TimeSpan.FromSeconds(Math.Max(0, _config().DebounceSeconds));
            var job = new Job(e.User.LocalID, e.Episode.ShokoSeriesID, e.Episode.LocalID, due, 1, null);
            _pending[(job.UserID, job.SeriesID)] = job;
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
        var due = _pending.Where(p => p.Value.Due <= now).OrderBy(p => p.Value.Due).ToList();
        foreach (var (key, job) in due)
        {
            // Skip it when a newer event replaced it in the meantime.
            if (!_pending.TryRemove(new KeyValuePair<(int, int), Job>(key, job)))
                continue;

            try
            {
                var failed = await RunAsync(job, cancellationToken).ConfigureAwait(false);
                if (failed.Count > 0)
                {
                    var retry = job with { Due = _time.GetUtcNow() + RetryDelay * job.Attempt, Attempt = job.Attempt + 1, Trackers = [.. failed] };
                    _pending.TryAdd(key, retry);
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

        var snapshot = ShokoAdapter.BuildSnapshot(series, episode, user, _userData);
        var retry = new List<string>();
        foreach (var lane in lanes)
        {
            var name = lane.Sync.Tracker.Name;
            try
            {
                var account = await lane.Account(user, cancellationToken).ConfigureAwait(false);
                try
                {
                    await lane.Sync.SyncAccountAsync(account, user.Username, snapshot, cancellationToken).ConfigureAwait(false);
                }
                catch (TrackerAuthException) when (lane.ForceRefresh is not null)
                {
                    // One refresh and one more try; a second refusal is final.
                    account = await lane.ForceRefresh(user, cancellationToken).ConfigureAwait(false);
                    if (account is not null)
                        await lane.Sync.SyncAccountAsync(account, user.Username, snapshot, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (TrackerException ex) when (ex.IsTransient && job.Attempt < MaxAttempts)
            {
                _logger.LogWarning("{Tracker} sync for user {UserID}, series {SeriesID} failed ({Message}); trying again in {Delay}.", name, job.UserID, job.SeriesID, ex.Message, RetryDelay * job.Attempt);
                retry.Add(lane.ID);
            }
            catch (TrackerException ex)
            {
                _logger.LogWarning("{Tracker} sync for user {UserID}, series {SeriesID} failed: {Message}", name, job.UserID, job.SeriesID, ex.Message);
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

    // Trackers: the trackers still to sync; null for all.
    internal sealed record Job(int UserID, int SeriesID, int EpisodeID, DateTimeOffset Due, int Attempt, ImmutableHashSet<string>? Trackers);
}
