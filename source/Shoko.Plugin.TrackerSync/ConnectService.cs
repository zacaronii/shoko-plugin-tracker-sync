// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.User;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// Connecting a tracker could not start.
/// </summary>
public class ConnectException(string message) : Exception(message);

/// <summary>
/// How a Connect ended, for the callback page. Never carries a token.
/// </summary>
/// <param name="Success">Whether the tracker is now connected.</param>
/// <param name="TrackerName">The tracker's name, when known.</param>
/// <param name="Message">What to show.</param>
/// <param name="AccountName">The tracker account's name, on success.</param>
public sealed record ConnectResult(bool Success, string? TrackerName, string Message, string? AccountName = null);

/// <summary>
/// What a user's connection to one tracker looks like, for the Connect page.
/// Never carries a token.
/// </summary>
/// <param name="Tracker">The tracker's ID.</param>
/// <param name="Name">The tracker's name.</param>
/// <param name="ClientConfigured">Whether the plugin has an API client for it.</param>
/// <param name="Connected">Whether the user has a token.</param>
/// <param name="AccountName">The tracker account's name.</param>
/// <param name="Enabled">Sync on.</param>
/// <param name="DryRun">Only log.</param>
/// <param name="ExpiresAt">When the access token expires, where known.</param>
/// <param name="Status">Why the plugin disconnected it, if it did.</param>
/// <param name="LiveSince">When live sync was turned on; <c>null</c> when it is not live.</param>
/// <param name="UndoWindowMinutes">The undo window in minutes; 0 is off.</param>
public sealed record TrackerConnection(string Tracker, string Name, bool ClientConfigured, bool Connected, string? AccountName, bool Enabled, bool DryRun, DateTimeOffset? ExpiresAt, string? Status, DateTimeOffset? LiveSince = null, int UndoWindowMinutes = TrackerSyncUserConfiguration.DefaultUndoWindowMinutes);

/// <summary>
/// The Connect flow. <see cref="Start"/> makes a single-use state value bound
/// to the Shoko user, the tracker and the browser that pressed Connect (a
/// random nonce the browser holds in an HttpOnly cookie), and, for
/// MyAnimeList, a PKCE verifier, and gives the tracker's authorize page. The tracker sends the browser back
/// to the plugin's callback with a code and that state;
/// <see cref="CompleteAsync"/> checks the state and that the same browser's
/// nonce came back with it, exchanges the code, reads the account's name and
/// saves the tokens to the user who started it. A link started by someone
/// else, opened in another browser, is refused.
/// Tokens are never logged and never sent back to the browser.
/// </summary>
public sealed class ConnectService
{
    /// <summary>The callback's path on the Shoko server.</summary>
    public const string CallbackPath = "/plugin/tracker-sync/callback";

    /// <summary>How long a state value stays usable.</summary>
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);

    internal const int MaxPending = 64;

    /// <summary>The start of the cookie name that holds a browser's nonce for a tracker.</summary>
    public const string NonceCookiePrefix = "tracker-sync-connect-";

    /// <summary>The cookie that holds a browser's Connect nonce for a tracker.</summary>
    public static string NonceCookieName(string trackerID) => NonceCookiePrefix + trackerID.ToLowerInvariant();

    /// <summary>Whether a value is a nonce the plugin could have made.</summary>
    public static bool IsValidNonce(string? nonce) => nonce is { Length: 43 } && nonce.AsSpan().IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_") < 0;

    private readonly IReadOnlyDictionary<string, ITrackerOAuth> _trackers;

    private readonly Func<TrackerSyncConfiguration> _config;

    private readonly IUserSettingsStore _store;

    private readonly Func<int, IUser?> _users;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the service.
    /// </summary>
    public ConnectService(IEnumerable<ITrackerOAuth> trackers, Func<TrackerSyncConfiguration> config, IUserSettingsStore store, Func<int, IUser?> users, TimeProvider time, ILogger logger)
    {
        _trackers = trackers.ToDictionary(t => t.ID, StringComparer.OrdinalIgnoreCase);
        _config = config;
        _store = store;
        _users = users;
        _time = time;
        _logger = logger;
    }

    /// <summary>The number of attempts waiting for their callback.</summary>
    internal int PendingCount => _pending.Count;

    /// <summary>
    /// The callback address the trackers must have registered: the configured
    /// base address, else the address the user reached Shoko on.
    /// </summary>
    /// <exception cref="ConnectException">Neither is known.</exception>
    public string CallbackUrl(Uri? requestBase)
    {
        var configured = _config().CallbackBaseUrl?.Trim();
        string? baseUrl = null;
        if (!string.IsNullOrEmpty(configured))
        {
            if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new ConnectException("The callback base address in the plugin's settings is not an http(s) address.");
            baseUrl = uri.GetLeftPart(UriPartial.Path);
        }
        else if (requestBase is { IsAbsoluteUri: true } && requestBase.Scheme is "http" or "https")
        {
            baseUrl = requestBase.GetLeftPart(UriPartial.Path);
        }

        if (baseUrl is null)
            throw new ConnectException("Shoko's address is not known; set the callback base address in the plugin's settings.");
        return baseUrl.TrimEnd('/') + CallbackPath;
    }

    /// <summary>
    /// Starts connecting a tracker for a user.
    /// </summary>
    /// <param name="user">The signed-in Shoko user; the tokens are saved to them only.</param>
    /// <param name="tracker">The tracker's ID.</param>
    /// <param name="requestBase">The address the user reached Shoko on.</param>
    /// <param name="browserNonce">The nonce in the starting browser's cookie (<see cref="NonceCookieName"/>); the callback must bring the same one.</param>
    /// <returns>The tracker's authorize page.</returns>
    /// <exception cref="ConnectException">The tracker is unknown, its client is not set, or the page is open on another address than the callback, where the browser's cookie would not reach the callback.</exception>
    public string Start(IUser user, string tracker, Uri? requestBase, string browserNonce)
    {
        if (!IsValidNonce(browserNonce))
            throw new ConnectException("The browser check for Connect is missing; reload the Connect page.");
        if (!_trackers.TryGetValue(tracker ?? string.Empty, out var oauth))
            throw new ConnectException($"There is no tracker \"{tracker}\".");

        var client = _config().CredentialsFor(oauth.ID);
        if (!client.IsSet)
            throw new ConnectException($"Set the {oauth.Name} client ID in the plugin's settings (Connect section) and save first.");
        if (!oauth.UsesPkce && string.IsNullOrWhiteSpace(client.ClientSecret))
            throw new ConnectException($"Set the {oauth.Name} client secret in the plugin's settings (Connect section) and save first.");

        var redirectUri = CallbackUrl(requestBase);
        // The nonce cookie is set on the address the page is open on; the callback must be on the same one.
        var callbackHost = new Uri(redirectUri).Host;
        if (requestBase is { IsAbsoluteUri: true } && !string.Equals(requestBase.Host, callbackHost, StringComparison.OrdinalIgnoreCase))
            throw new ConnectException($"Open this page on {new Uri(redirectUri).GetLeftPart(UriPartial.Authority)} to connect: the callback address is there, and the browser check that protects Connect only works on the same address.");
        Prune();

        var state = Pkce.NewState();
        var verifier = oauth.UsesPkce ? Pkce.NewVerifier() : null;
        _pending[state] = new Pending(user.LocalID, oauth.ID, redirectUri, verifier, _time.GetUtcNow() + StateLifetime, browserNonce);
        _logger.LogDebug("{User} started connecting {Tracker}; the callback is {Callback}.", user.Username, oauth.Name, redirectUri);
        return oauth.BuildAuthorizeUrl(client, redirectUri, state, verifier is null ? null : Pkce.PlainChallenge(verifier));
    }

    /// <summary>
    /// Finishes connecting: checks the state and the browser's nonce,
    /// exchanges the code and saves the tokens to the user who started it.
    /// Never throws for a bad request.
    /// </summary>
    /// <param name="state">The state value the tracker sent back.</param>
    /// <param name="code">The authorization code.</param>
    /// <param name="error">The tracker's error, if it refused.</param>
    /// <param name="browserNonce">The nonce cookie this browser holds for a tracker ID.</param>
    /// <param name="cancellationToken">Stops the exchange.</param>
    public async Task<ConnectResult> CompleteAsync(string? state, string? code, string? error, Func<string, string?> browserNonce, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(state))
        {
            _logger.LogWarning("A Connect callback came without a state value; refused.");
            return new(false, null, "This link has no state value, so it cannot be matched to a Connect you started. Start again from the Connect page.");
        }

        // Single use: whatever happens next, this state is spent.
        if (!_pending.TryRemove(state, out var pending))
        {
            _logger.LogWarning("A Connect callback came with an unknown or already used state value; refused.");
            return new(false, null, "This link does not match a Connect you started, or it was already used. Start again from the Connect page.");
        }

        var oauth = _trackers[pending.Tracker];
        var nonce = browserNonce(pending.Tracker);
        if (nonce is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(nonce), Encoding.ASCII.GetBytes(pending.BrowserNonce)))
        {
            _logger.LogWarning("A Connect callback for {Tracker} came to a browser other than the one that pressed Connect; refused.", oauth.Name);
            return new(false, oauth.Name, "This link was started in another browser (or this browser's cookies were cleared). Press Connect again on the Connect page, in this browser.");
        }

        if (pending.ExpiresAt <= _time.GetUtcNow())
            return new(false, oauth.Name, $"This Connect took longer than {StateLifetime.TotalMinutes:0} minutes. Start again.");

        if (!string.IsNullOrEmpty(error))
            return new(false, oauth.Name, $"{oauth.Name} did not authorize the connection ({Sanitize(error)}).");
        if (string.IsNullOrEmpty(code))
            return new(false, oauth.Name, $"{oauth.Name} sent no authorization code.");

        if (_users(pending.UserID) is not { } user)
            return new(false, oauth.Name, "The Shoko user who started this Connect no longer exists.");

        TokenSet tokens;
        try
        {
            tokens = await oauth.ExchangeCodeAsync(_config().CredentialsFor(oauth.ID), code, pending.RedirectUri, pending.Verifier, cancellationToken).ConfigureAwait(false);
        }
        catch (TrackerException ex)
        {
            _logger.LogWarning("Connecting {Tracker} for {User} failed: {Message}", oauth.Name, user.Username, ex.Message);
            return new(false, oauth.Name, $"{oauth.Name} did not give a token: {ex.Message}");
        }

        string? name = null;
        try
        {
            name = await oauth.GetViewerNameAsync(tokens.AccessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (TrackerException ex)
        {
            _logger.LogWarning("Connected {Tracker} for {User}, but reading the account name failed: {Message}", oauth.Name, user.Username, ex.Message);
        }

        var now = _time.GetUtcNow();
        _store.Update(user, c =>
        {
            var wasLive = c.IsLive(oauth.ID);
            if (oauth.ID == TrackerIDs.Anilist)
            {
                c.AccessToken = tokens.AccessToken;
                c.AnilistName = name;
                c.AnilistStatus = null;
                c.Enabled = true;
            }
            else
            {
                c.MalAccessToken = tokens.AccessToken;
                c.MalRefreshToken = tokens.RefreshToken;
                c.MalTokenExpiresAt = tokens.ExpiresAt;
                c.MalName = name;
                c.MalStatus = null;
                c.MalEnabled = true;
            }

            c.UpdateLiveSince(oauth.ID, now, wasLive);
        });
        _logger.LogInformation("Connected {User} to {Tracker} as {Account}.", user.Username, oauth.Name, name ?? "an account whose name could not be read");
        return new(true, oauth.Name, name is null ? $"Connected to {oauth.Name}." : $"Connected as {name}.", name);
    }

    /// <summary>
    /// Removes a user's tokens for a tracker and turns it off.
    /// </summary>
    /// <exception cref="ConnectException">The tracker is unknown.</exception>
    public void Disconnect(IUser user, string tracker)
    {
        if (!_trackers.TryGetValue(tracker ?? string.Empty, out var oauth))
            throw new ConnectException($"There is no tracker \"{tracker}\".");
        _store.Update(user, c =>
        {
            if (oauth.ID == TrackerIDs.Anilist)
            {
                c.AccessToken = null;
                c.AnilistName = null;
                c.AnilistStatus = null;
                c.Enabled = false;
            }
            else
            {
                c.MalAccessToken = null;
                c.MalRefreshToken = null;
                c.MalTokenExpiresAt = null;
                c.MalName = null;
                c.MalStatus = null;
                c.MalEnabled = false;
            }

            c.UpdateLiveSince(oauth.ID, _time.GetUtcNow());
        });
        _logger.LogInformation("{User} disconnected {Tracker}.", user.Username, oauth.Name);
    }

    /// <summary>
    /// Sets a user's switches for a tracker: sync, dry run and, when given,
    /// the undo window. Going live records "live since" as now; leaving live
    /// clears it.
    /// </summary>
    /// <exception cref="ConnectException">The tracker is unknown, or the undo window is not one of the choices.</exception>
    public void SetSwitches(IUser user, string tracker, bool enabled, bool dryRun, int? undoWindowMinutes = null)
    {
        if (!_trackers.TryGetValue(tracker ?? string.Empty, out var oauth))
            throw new ConnectException($"There is no tracker \"{tracker}\".");
        if (undoWindowMinutes is { } minutes && !TrackerSyncUserConfiguration.UndoWindowChoices.Contains(minutes))
            throw new ConnectException($"The undo window must be one of {string.Join(", ", TrackerSyncUserConfiguration.UndoWindowChoices)} minutes.");
        var now = _time.GetUtcNow();
        DateTimeOffset? liveSince = null;
        _store.Update(user, c =>
        {
            var wasLive = c.IsLive(oauth.ID);
            if (oauth.ID == TrackerIDs.Anilist)
            {
                (c.Enabled, c.DryRun) = (enabled, dryRun);
                c.UndoWindowMinutes = undoWindowMinutes ?? c.UndoWindowMinutes;
            }
            else
            {
                (c.MalEnabled, c.MalDryRun) = (enabled, dryRun);
                c.MalUndoWindowMinutes = undoWindowMinutes ?? c.MalUndoWindowMinutes;
            }

            liveSince = c.UpdateLiveSince(oauth.ID, now, wasLive);
        });
        _logger.LogInformation("{User} set {Tracker}: sync {Enabled}, dry run {DryRun}{Undo}; {Live}.", user.Username, oauth.Name, enabled ? "on" : "off", dryRun ? "on" : "off", undoWindowMinutes is { } m ? $", undo window {(m is 0 ? "off" : m + " minutes")}" : string.Empty, liveSince is { } since ? $"live since {since:u}" : "not live");
    }

    /// <summary>
    /// The user's options for both trackers.
    /// </summary>
    public SyncOptions GetOptions(IUser user)
    {
        var s = _store.Load(user);
        return new SyncOptions { SyncRewatches = s.SyncRewatches, ResumePausedDropped = s.ResumePausedDropped, MakeNewEntriesPrivate = s.MakeNewEntriesPrivate };
    }

    /// <summary>
    /// Sets the user's options for both trackers; a <c>null</c> keeps one.
    /// </summary>
    public void SetOptions(IUser user, SyncOptions options)
    {
        _store.Update(user, c =>
        {
            c.SyncRewatches = options.SyncRewatches ?? c.SyncRewatches;
            c.ResumePausedDropped = options.ResumePausedDropped ?? c.ResumePausedDropped;
            c.MakeNewEntriesPrivate = options.MakeNewEntriesPrivate ?? c.MakeNewEntriesPrivate;
        });
        _logger.LogInformation("{User} set options: rewatches {Rewatches}, resume paused/dropped {Resume}, new entries private {Private}.", user.Username, options.SyncRewatches?.ToString() ?? "kept", options.ResumePausedDropped?.ToString() ?? "kept", options.MakeNewEntriesPrivate?.ToString() ?? "kept");
    }

    /// <summary>
    /// The user's never-sync list.
    /// </summary>
    public IReadOnlyList<int> GetExcluded(IUser user) => [.. (_store.Load(user).ExcludedAnidbIDs ?? []).Distinct().Order()];

    /// <summary>
    /// Adds a series to, or takes it off, the user's never-sync list.
    /// </summary>
    /// <exception cref="ConnectException">The ID is not an AniDB anime ID.</exception>
    public void SetExcluded(IUser user, int anidbID, bool excluded)
    {
        if (anidbID <= 0)
            throw new ConnectException("An AniDB anime ID is a positive number, as in anidb.net/anime/12345.");
        _store.Update(user, c =>
        {
            var list = new List<int>(c.ExcludedAnidbIDs ?? []);
            list.RemoveAll(id => id == anidbID);
            if (excluded)
                list.Add(anidbID);
            c.ExcludedAnidbIDs = [.. list.Order()];
        });
        _logger.LogInformation("{User} {Change} AniDB {AnidbID} {Where} their never-sync list.", user.Username, excluded ? "added" : "removed", anidbID, excluded ? "to" : "from");
    }

    /// <summary>
    /// The user's connections, for the Connect page. No tokens.
    /// </summary>
    public IReadOnlyList<TrackerConnection> GetConnections(IUser user)
    {
        var config = _config();
        var settings = _store.Load(user);
        var result = new List<TrackerConnection>();
        foreach (var oauth in _trackers.Values.OrderBy(t => t.ID == TrackerIDs.Anilist ? 0 : 1))
        {
            var configured = config.CredentialsFor(oauth.ID).IsSet;
            result.Add(oauth.ID == TrackerIDs.Anilist
                ? new(oauth.ID, oauth.Name, configured, !string.IsNullOrWhiteSpace(settings.AccessToken), settings.AnilistName, settings.Enabled, settings.DryRun, null, settings.AnilistStatus, settings.LiveSince, settings.UndoWindowMinutes)
                : new(oauth.ID, oauth.Name, configured, !string.IsNullOrWhiteSpace(settings.MalAccessToken) || !string.IsNullOrWhiteSpace(settings.MalRefreshToken), settings.MalName, settings.MalEnabled, settings.MalDryRun, settings.MalTokenExpiresAt, settings.MalStatus, settings.MalLiveSince, settings.MalUndoWindowMinutes));
        }

        return result;
    }

    private void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var (key, value) in _pending)
        {
            if (value.ExpiresAt <= now)
                _pending.TryRemove(key, out _);
        }

        // Keep the newest few; nobody needs more attempts open than that.
        var excess = _pending.Count - (MaxPending - 1);
        if (excess > 0)
        {
            foreach (var (key, _) in _pending.OrderBy(p => p.Value.ExpiresAt).Take(excess).ToList())
                _pending.TryRemove(key, out _);
        }
    }

    private static string Sanitize(string text)
    {
        var clean = new string([.. text.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ' ' or '.').Take(80)]);
        return clean.Length is 0 ? "no reason given" : clean;
    }

    private sealed record Pending(int UserID, string Tracker, string RedirectUri, string? Verifier, DateTimeOffset ExpiresAt, string BrowserNonce);
}
