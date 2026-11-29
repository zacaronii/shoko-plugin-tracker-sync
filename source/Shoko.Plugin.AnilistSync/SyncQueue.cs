// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
/// Listens for Shoko users watching episodes, gathers the events of one
/// series for a few seconds, then syncs it. Failures are logged and, when
/// they may pass, tried again later; nothing is ever thrown back into Shoko.
/// </summary>
public sealed class SyncQueue : BackgroundService
{
    internal const int MaxAttempts = 3;

    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    private readonly IUserDataService _userData;

    private readonly IUserService _users;

    private readonly IMetadataService _metadata;

    private readonly Func<IUser, AnilistSyncUserConfiguration?> _ownSettings;

    private readonly Func<AnilistSyncConfiguration> _config;

    private readonly SyncService _sync;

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
        IUserConfigurationService userConfigurations,
        ConfigurationProvider<AnilistSyncConfiguration> configurationProvider,
        SyncService sync,
        ILogger<SyncQueue> logger
    ) : this(userData, users, metadata, user => userConfigurations.Load<AnilistSyncUserConfiguration>(user, AnilistSyncUserConfiguration.ID), () => configurationProvider.Load(), sync, TimeProvider.System, logger) { }

    internal SyncQueue(
        IUserDataService userData,
        IUserService users,
        IMetadataService metadata,
        Func<IUser, AnilistSyncUserConfiguration?> ownSettings,
        Func<AnilistSyncConfiguration> config,
        SyncService sync,
        TimeProvider time,
        ILogger logger
    )
    {
        _userData = userData;
        _users = users;
        _metadata = metadata;
        _ownSettings = ownSettings;
        _config = config;
        _sync = sync;
        _time = time;
        _logger = logger;
    }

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
            if (Settings(e.User) is not { IsActive: true })
                return;

            var due = _time.GetUtcNow() + TimeSpan.FromSeconds(Math.Max(0, _config().DebounceSeconds));
            var job = new Job(e.User.LocalID, e.Episode.ShokoSeriesID, e.Episode.LocalID, due, 1);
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
                await RunAsync(job, cancellationToken).ConfigureAwait(false);
            }
            catch (TrackerException ex) when (ex.IsTransient && job.Attempt < MaxAttempts)
            {
                _logger.LogWarning("Sync for user {UserID}, series {SeriesID} failed ({Message}); trying again in {Delay}.", job.UserID, job.SeriesID, ex.Message, RetryDelay * job.Attempt);
                var retry = job with { Due = _time.GetUtcNow() + RetryDelay * job.Attempt, Attempt = job.Attempt + 1 };
                _pending.TryAdd(key, retry);
            }
            catch (TrackerException ex)
            {
                _logger.LogWarning("Sync for user {UserID}, series {SeriesID} failed: {Message}", job.UserID, job.SeriesID, ex.Message);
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

    private async Task RunAsync(Job job, CancellationToken cancellationToken)
    {
        if (_users.GetUserByID(job.UserID) is not { } user)
            return;
        var settings = Settings(user);
        if (settings is not { IsActive: true })
            return;
        if (_metadata.GetShokoSeriesByID(job.SeriesID) is not { } series || _metadata.GetShokoEpisodeByID(job.EpisodeID) is not { } episode)
            return;

        var snapshot = ShokoAdapter.BuildSnapshot(series, episode, user, _userData);
        await _sync.SyncAsync(settings, user.Username, snapshot, cancellationToken).ConfigureAwait(false);
    }

    private AnilistUserSettings? Settings(IUser user)
    {
        AnilistSyncUserConfiguration? own = null;
        try
        {
            own = _ownSettings(user);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to read the AniList Sync user configuration of {User}.", user.Username);
        }

        return ShokoAdapter.ResolveSettings(user.Username, own, _config());
    }

    internal sealed record Job(int UserID, int SeriesID, int EpisodeID, DateTimeOffset Due, int Attempt);
}
