// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.User;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// Reads and changes a user's own <c>tracker-sync</c> user configuration.
/// Changes are made one at a time, so a token refresh and a Connect never
/// overwrite each other.
/// </summary>
public interface IUserSettingsStore
{
    /// <summary>
    /// The user's settings; a new, default instance when none are stored.
    /// </summary>
    TrackerSyncUserConfiguration Load(IUser user);

    /// <summary>
    /// Loads the user's settings, applies a change and saves them.
    /// </summary>
    void Update(IUser user, Action<TrackerSyncUserConfiguration> change);
}

/// <summary>
/// The store on Shoko's user configurations.
/// </summary>
public sealed class UserSettingsStore(IUserConfigurationService userConfigurations) : IUserSettingsStore
{
    private readonly Lock _lock = new();

    /// <inheritdoc/>
    public TrackerSyncUserConfiguration Load(IUser user)
        => userConfigurations.Load<TrackerSyncUserConfiguration>(user, TrackerSyncUserConfiguration.ID);

    /// <inheritdoc/>
    public void Update(IUser user, Action<TrackerSyncUserConfiguration> change)
    {
        lock (_lock)
        {
            var config = Load(user);
            change(config);
            userConfigurations.Save(user, TrackerSyncUserConfiguration.ID, config);
        }
    }
}

/// <summary>
/// Keeps a tracker's "live since" in a user's own settings.
/// </summary>
public static class LiveSinceRecorder
{
    /// <summary>
    /// The tracker's "live since" for the user: recorded as
    /// <paramref name="now"/> when the tracker is live with none recorded
    /// (switched on some other way than the Connect page), cleared when it is
    /// not live. Saves only when something changes.
    /// </summary>
    /// <returns>The "live since" in force; <c>null</c> when the tracker is not live.</returns>
    public static DateTimeOffset? Ensure(IUserSettingsStore store, IUser user, string tracker, DateTimeOffset now)
    {
        var settings = store.Load(user);
        var current = settings.GetLiveSince(tracker);
        if (settings.IsLive(tracker) == current.HasValue)
            return current;

        DateTimeOffset? result = null;
        store.Update(user, c => result = c.UpdateLiveSince(tracker, now));
        return result;
    }
}

/// <summary>
/// Hands out a user's MyAnimeList account, refreshing the access token
/// before it expires. A refresh token MAL refuses disconnects the user (the
/// tokens are cleared and the reason is saved), which is logged once and
/// never retried; a refresh that fails for any other reason keeps the tokens
/// and is retried by the queue later.
/// </summary>
public sealed class MalAccountSource
{
    /// <summary>
    /// How long before expiry the access token is refreshed.
    /// </summary>
    public static readonly TimeSpan RefreshAhead = TimeSpan.FromDays(2);

    private readonly ITrackerOAuth _oauth;

    private readonly IUserSettingsStore _store;

    private readonly Func<TrackerSyncConfiguration> _config;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// Creates the source.
    /// </summary>
    public MalAccountSource(ITrackerOAuth oauth, IUserSettingsStore store, Func<TrackerSyncConfiguration> config, TimeProvider time, ILogger logger)
    {
        _oauth = oauth;
        _store = store;
        _config = config;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Whether the user has MyAnimeList on and a token.
    /// </summary>
    public bool IsActive(IUser user) => Load(user) is { IsMalActive: true };

    /// <summary>
    /// The user's MyAnimeList account, with a fresh access token; <c>null</c>
    /// when MyAnimeList is off or disconnected.
    /// </summary>
    /// <exception cref="TrackerException">A refresh failed for a passing reason.</exception>
    public async Task<TrackerAccount?> GetAccountAsync(IUser user, CancellationToken cancellationToken)
    {
        var settings = Load(user);
        if (settings is not { IsMalActive: true })
            return null;

        var needsRefresh = string.IsNullOrWhiteSpace(settings.MalAccessToken)
            || settings.MalTokenExpiresAt is { } expires && expires - _time.GetUtcNow() < RefreshAhead;
        if (needsRefresh && !string.IsNullOrWhiteSpace(settings.MalRefreshToken))
            settings = await RefreshAsync(user, settings.MalRefreshToken, cancellationToken).ConfigureAwait(false);

        return settings is { IsMalActive: true, MalAccessToken: { Length: > 0 } token }
            ? Account(token, settings)
            : null;
    }

    /// <summary>
    /// Refreshes the token now, after MAL refused it; <c>null</c> when that
    /// was not possible.
    /// </summary>
    /// <exception cref="TrackerException">A refresh failed for a passing reason.</exception>
    public async Task<TrackerAccount?> ForceRefreshAsync(IUser user, CancellationToken cancellationToken)
    {
        var settings = Load(user);
        if (settings is not { IsMalActive: true } || string.IsNullOrWhiteSpace(settings.MalRefreshToken))
        {
            if (settings is { IsMalActive: true })
                Disconnect(user, "MyAnimeList refused the access token and there is no refresh token. Connect again.");
            return null;
        }

        settings = await RefreshAsync(user, settings.MalRefreshToken, cancellationToken).ConfigureAwait(false);
        return settings is { IsMalActive: true, MalAccessToken: { Length: > 0 } token }
            ? Account(token, settings)
            : null;
    }

    /// <summary>
    /// Refreshes a connected user's tokens now, whatever their expiry, so
    /// the refresh token never goes stale between syncs. A refused refresh
    /// token disconnects the user ("reconnect needed"); any other failure
    /// keeps the tokens.
    /// </summary>
    /// <returns>Whether new tokens were saved.</returns>
    /// <exception cref="TrackerException">The refresh failed for a passing reason.</exception>
    public async Task<bool> RefreshNowAsync(IUser user, CancellationToken cancellationToken)
    {
        var settings = Load(user);
        if (settings is null || string.IsNullOrWhiteSpace(settings.MalRefreshToken))
            return false;
        var refreshed = await RefreshAsync(user, settings.MalRefreshToken, cancellationToken).ConfigureAwait(false);
        return refreshed is { MalAccessToken.Length: > 0 } && refreshed.MalRefreshToken != settings.MalRefreshToken;
    }

    /// <summary>
    /// The user's MyAnimeList "live since", recorded now when MyAnimeList is
    /// live with none recorded; <c>null</c> when it is not live.
    /// </summary>
    public DateTimeOffset? MarkLive(IUser user, DateTimeOffset now) => LiveSinceRecorder.Ensure(_store, user, TrackerIDs.MyAnimeList, now);

    private static TrackerAccount Account(string token, TrackerSyncUserConfiguration settings)
        => new(token, settings.MalDryRun, settings.SyncRewatches, AnilistUserSettings.UndoWindow(settings.MalUndoWindowMinutes), settings.MalLiveSince, settings.ResumePausedDropped, settings.MakeNewEntriesPrivate) { Excluded = settings.ExcludedSet };

    private async Task<TrackerSyncUserConfiguration?> RefreshAsync(IUser user, string refreshToken, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another sync may have refreshed it while this one waited.
            var current = Load(user);
            if (current is null || current.MalRefreshToken != refreshToken)
                return current;

            var client = _config().CredentialsFor(TrackerIDs.MyAnimeList);
            TokenSet tokens;
            try
            {
                if (!client.IsSet)
                    throw new TrackerClientException("The plugin has no MyAnimeList client ID.");
                tokens = await _oauth.RefreshAsync(client, refreshToken, cancellationToken).ConfigureAwait(false);
            }
            catch (TrackerClientException ex)
            {
                // The admin's to fix, not the user's: the tokens are kept, and the page says what is wrong.
                var status = $"The MyAnimeList token could not be refreshed: {ex.Message} A Shoko admin needs to check the MyAnimeList client ID and secret. You stay connected.";
                if (current.MalStatus != status)
                    _store.Update(user, c => c.MalStatus = status);
                throw;
            }
            catch (TrackerException ex) when (!ex.IsTransient)
            {
                Disconnect(user, $"Refreshing the MyAnimeList token failed: {ex.Message} Connect again.");
                return null;
            }

            // One save holds the new access token, the rotated refresh token and the expiry together:
            // MyAnimeList stops taking the old refresh token once it hands out a new one.
            _store.Update(user, c =>
            {
                c.MalAccessToken = tokens.AccessToken;
                // MAL hands out a new refresh token each time; keep the old one if it does not.
                c.MalRefreshToken = tokens.RefreshToken ?? c.MalRefreshToken;
                c.MalTokenExpiresAt = tokens.ExpiresAt;
                c.MalStatus = null;
            });
            _logger.LogInformation("Refreshed the MyAnimeList token of {User}; it expires {Expires}.", user.Username, tokens.ExpiresAt?.ToString("u") ?? "at an unknown time");
            return Load(user);
        }
        finally
        {
            _lock.Release();
        }
    }

    private void Disconnect(IUser user, string reason)
    {
        _store.Update(user, c =>
        {
            c.MalAccessToken = null;
            c.MalRefreshToken = null;
            c.MalTokenExpiresAt = null;
            c.MalStatus = $"Reconnect needed ({_time.GetUtcNow():u}): {reason}";
        });
        _logger.LogWarning("MyAnimeList is disconnected for {User}: {Reason}", user.Username, reason);
    }

    private TrackerSyncUserConfiguration? Load(IUser user)
    {
        try
        {
            return _store.Load(user);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to read the Tracker Sync user configuration of {User}.", user.Username);
            return null;
        }
    }
}
