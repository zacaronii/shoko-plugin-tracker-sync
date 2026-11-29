// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.User;

namespace Shoko.Plugin.AnilistSync;

/// <summary>
/// Reads and changes a user's own <c>anilist-sync</c> user configuration.
/// Changes are made one at a time, so a token refresh and a Connect never
/// overwrite each other.
/// </summary>
public interface IUserSettingsStore
{
    /// <summary>
    /// The user's settings; a new, default instance when none are stored.
    /// </summary>
    AnilistSyncUserConfiguration Load(IUser user);

    /// <summary>
    /// Loads the user's settings, applies a change and saves them.
    /// </summary>
    void Update(IUser user, Action<AnilistSyncUserConfiguration> change);
}

/// <summary>
/// The store on Shoko's user configurations.
/// </summary>
public sealed class UserSettingsStore(IUserConfigurationService userConfigurations) : IUserSettingsStore
{
    private readonly Lock _lock = new();

    /// <inheritdoc/>
    public AnilistSyncUserConfiguration Load(IUser user)
        => userConfigurations.Load<AnilistSyncUserConfiguration>(user, AnilistSyncUserConfiguration.ID);

    /// <inheritdoc/>
    public void Update(IUser user, Action<AnilistSyncUserConfiguration> change)
    {
        lock (_lock)
        {
            var config = Load(user);
            change(config);
            userConfigurations.Save(user, AnilistSyncUserConfiguration.ID, config);
        }
    }
}

/// <summary>
/// Hands out a user's MyAnimeList account, refreshing the access token
/// before it expires. A refresh MAL refuses disconnects the user (the
/// tokens are cleared and the reason is saved), which is logged once and
/// never retried; a refresh that fails for a passing reason is retried by
/// the queue later.
/// </summary>
public sealed class MalAccountSource
{
    /// <summary>
    /// How long before expiry the access token is refreshed.
    /// </summary>
    public static readonly TimeSpan RefreshAhead = TimeSpan.FromDays(2);

    private readonly ITrackerOAuth _oauth;

    private readonly IUserSettingsStore _store;

    private readonly Func<AnilistSyncConfiguration> _config;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// Creates the source.
    /// </summary>
    public MalAccountSource(ITrackerOAuth oauth, IUserSettingsStore store, Func<AnilistSyncConfiguration> config, TimeProvider time, ILogger logger)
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
            ? new TrackerAccount(token, settings.MalDryRun, settings.SyncRewatches)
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
            ? new TrackerAccount(token, settings.MalDryRun, settings.SyncRewatches)
            : null;
    }

    private async Task<AnilistSyncUserConfiguration?> RefreshAsync(IUser user, string refreshToken, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another sync may have refreshed it while this one waited.
            var current = Load(user);
            if (current is null || current.MalRefreshToken != refreshToken)
                return current;

            var client = _config().CredentialsFor(TrackerIDs.MyAnimeList);
            if (!client.IsSet)
            {
                Disconnect(user, "The MyAnimeList token needs refreshing, but the plugin has no MyAnimeList client ID. Set it, then connect again.");
                return null;
            }

            TokenSet tokens;
            try
            {
                tokens = await _oauth.RefreshAsync(client, refreshToken, cancellationToken).ConfigureAwait(false);
            }
            catch (TrackerException ex) when (!ex.IsTransient)
            {
                Disconnect(user, $"Refreshing the MyAnimeList token failed: {ex.Message} Connect again.");
                return null;
            }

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
            c.MalStatus = $"Disconnected {_time.GetUtcNow():u}: {reason}";
        });
        _logger.LogWarning("MyAnimeList is disconnected for {User}: {Reason}", user.Username, reason);
    }

    private AnilistSyncUserConfiguration? Load(IUser user)
    {
        try
        {
            return _store.Load(user);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to read the AniList Sync user configuration of {User}.", user.Username);
            return null;
        }
    }
}
