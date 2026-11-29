// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.AnilistSync;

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
}

/// <summary>
/// Syncs one user's watch state of one series to one tracker.
/// </summary>
public sealed class SyncService
{
    private readonly ITrackerService _client;

    private readonly IMappingSource _mappings;

    private readonly Func<AnilistSyncConfiguration> _config;

    private readonly ILogger _logger;

    /// <summary>
    /// Creates the service.
    /// </summary>
    public SyncService(ITrackerService client, IMappingSource mappings, Func<AnilistSyncConfiguration> config, ILogger logger)
    {
        _client = client;
        _mappings = mappings;
        _config = config;
        _logger = logger;
    }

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
        => SyncAccountAsync(settings is { IsActive: true } ? new TrackerAccount(settings.AccessToken!, settings.DryRun, settings.SyncRewatches) : null, username, snapshot, cancellationToken);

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
    {
        if (account is null || string.IsNullOrWhiteSpace(account.Token))
            return [SyncOutcome.Inactive];

        var config = _config();
        var mapped = await _mappings.GetAsync(snapshot.AnidbAnimeID, _client.ID, cancellationToken).ConfigureAwait(false);
        // Shoko's links come from the AniList metadata plugin, so they only name AniList entries.
        var linked = _client.ID == TrackerIDs.Anilist ? snapshot.LinkedMediaIDs : [];
        var targets = SyncRules.ResolveTargets(linked, mapped, config.UseShokoLinks)
            .Where(t => t.Contains(snapshot.TriggerEpisodeNumber))
            .ToList();
        if (targets.Count is 0)
        {
            _logger.LogInformation("No {Tracker} entry found for {Series} (AniDB {AnidbID}) episode {Episode}; nothing sent for {User}.", _client.Name, snapshot.SeriesName, snapshot.AnidbAnimeID, snapshot.TriggerEpisodeNumber, username);
            return [SyncOutcome.NoTarget];
        }

        var token = account.Token;
        var outcomes = new List<SyncOutcome>();
        foreach (var target in targets)
        {
            var media = await _client.GetMediaAsync(token, target.MediaID, cancellationToken).ConfigureAwait(false);
            if (media is null)
            {
                _logger.LogWarning("{Tracker} has no anime {MediaID}, mapped from {Series} (AniDB {AnidbID}).", _client.Name, target.MediaID, snapshot.SeriesName, snapshot.AnidbAnimeID);
                outcomes.Add(SyncOutcome.NotOnTracker);
                continue;
            }

            var update = SyncRules.Plan(media, target, snapshot, account.SyncRewatches);
            if (update is null)
            {
                _logger.LogDebug("{Tracker} {MediaID} is up to date for {User} ({Series}).", _client.Name, target.MediaID, username, snapshot.SeriesName);
                outcomes.Add(SyncOutcome.UpToDate);
                continue;
            }

            if (account.DryRun)
            {
                _logger.LogInformation("Dry run for {User}: would send {Tracker} update ({Update}) for {Series} (AniDB {AnidbID}); it has {Current}.", username, _client.Name, update, snapshot.SeriesName, snapshot.AnidbAnimeID, Describe(media));
                outcomes.Add(SyncOutcome.DryRun);
                continue;
            }

            await _client.SaveEntryAsync(token, update, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Sent {Tracker} update for {User}: ({Update}) for {Series} (AniDB {AnidbID}); it had {Current}.", _client.Name, username, update, snapshot.SeriesName, snapshot.AnidbAnimeID, Describe(media));
            outcomes.Add(SyncOutcome.Sent);
        }

        return outcomes;
    }

    private static string Describe(TrackerMedia media)
        => media.Entry is { } entry
            ? $"{(entry.Status is { } s ? s.ToString().ToUpperInvariant() : "no status")} at {entry.Progress}/{media.Episodes?.ToString() ?? "?"}"
            : $"no entry (0/{media.Episodes?.ToString() ?? "?"})";
}
