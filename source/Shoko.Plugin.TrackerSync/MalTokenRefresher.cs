// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// Refreshes every connected user's MyAnimeList tokens about once a day,
/// whether or not anything is synced, so an idle account never runs out. A
/// refresh MyAnimeList refuses marks the account "reconnect needed" on the
/// Connect page. Nothing is thrown back into Shoko.
/// </summary>
public sealed class MalTokenRefresher : BackgroundService
{
    /// <summary>How often the tokens are refreshed.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>How long after start the first round runs.</summary>
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(5);

    private readonly IUserService _users;

    private readonly MalAccountSource _accounts;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    /// <summary>
    /// Creates the refresher.
    /// </summary>
    public MalTokenRefresher(IUserService users, MalAccountSource accounts, TimeProvider time, ILogger<MalTokenRefresher> logger)
        : this(users, accounts, time, (ILogger)logger) { }

    internal MalTokenRefresher(IUserService users, MalAccountSource accounts, TimeProvider time, ILogger logger)
    {
        _users = users;
        _accounts = accounts;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstDelay, _time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Interval, _time);
            do
            {
                await RefreshAllAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// One round: refreshes the tokens of every user connected to MyAnimeList.
    /// </summary>
    /// <returns>How many users got new tokens.</returns>
    internal async Task<int> RefreshAllAsync(CancellationToken cancellationToken)
    {
        var refreshed = 0;
        Shoko.Abstractions.User.IUser[] users;
        try
        {
            users = [.. _users.GetUsers()];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to list the Shoko users for the MyAnimeList token refresh.");
            return 0;
        }

        foreach (var user in users)
        {
            try
            {
                if (await _accounts.RefreshNowAsync(user, cancellationToken).ConfigureAwait(false))
                    refreshed++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TrackerException ex)
            {
                _logger.LogWarning("The daily MyAnimeList token refresh for {User} failed ({Message}); the tokens are kept and tried again with the next sync or tomorrow.", user.Username, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The daily MyAnimeList token refresh for {User} failed.", user.Username);
            }
        }

        return refreshed;
    }
}
