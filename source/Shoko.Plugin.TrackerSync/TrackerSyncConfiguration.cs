// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.UI.Attributes;
using Shoko.Abstractions.UI.Enums;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// The plugin's server-wide settings, shown under the plugin in Shoko's
/// settings. Each user's own tracker settings live in
/// <see cref="TrackerSyncUserConfiguration"/>; <see cref="Accounts"/> is the
/// AniList half kept here, for servers whose Web UI cannot edit user
/// configurations yet.
/// </summary>
[Display(Name = "Tracker Sync", Description = "Sends watch progress to AniList and MyAnimeList. Set each tracker's API client under Connect, then press Connect AniList or Connect MyAnimeList (or open the Connect page as any user).")]
public class TrackerSyncConfiguration : IPluginConfiguration
{
    /// <summary>
    /// Where the AniDB to AniList mapping file is downloaded from.
    /// </summary>
    [Display(Name = "Mappings URL", Description = "The anibridge-mappings file used to find the AniList entry of an AniDB anime when Shoko has no AniList link for it. Plain JSON (mappings.json or mappings.min.json).")]
    [DefaultValue(DefaultMappingsUrl)]
    public string MappingsUrl { get; set; } = DefaultMappingsUrl;

    /// <summary>
    /// How old the cached mapping file may get before it is downloaded again.
    /// </summary>
    [Display(Name = "Refresh mappings after (hours)", Description = "The cached mapping file is downloaded again once it is this old. When a download fails the cached file is kept.")]
    [Range(1, 24 * 30)]
    [DefaultValue(DefaultMappingsRefreshHours)]
    public int MappingsRefreshHours { get; set; } = DefaultMappingsRefreshHours;

    /// <summary>
    /// Whether Shoko's own AniList links (from the AniList metadata plugin)
    /// are used before the mapping file.
    /// </summary>
    [Display(Name = "Use Shoko's AniList links", Description = "When the AniList metadata plugin has linked a series to AniList, use that link first. MyAnimeList uses the MAL ID stored with that AniList entry when the mapping file has no entry.")]
    [DefaultValue(true)]
    public bool UseShokoLinks { get; set; } = true;

    /// <summary>
    /// The most AniList requests sent per minute, for all users together.
    /// </summary>
    [Display(Name = "AniList requests per minute", Description = "Shared by all users. AniList's limit is 90 a minute but often lowered to 30; the plugin uses at most 30, and 25 by default. AniList's Retry-After and X-RateLimit-Remaining are honoured on top.")]
    [Range(1, MaxRequestsPerMinute)]
    [DefaultValue(DefaultRequestsPerMinute)]
    public int RequestsPerMinute { get; set; } = DefaultRequestsPerMinute;

    /// <summary>
    /// How long to wait after the last watch event of a series before syncing
    /// it, so marking a whole season watched sends one update.
    /// </summary>
    [Display(Name = "Wait before syncing (seconds)", Description = "Watch events for one series are gathered for this long and sent as one update.")]
    [Range(0, 600)]
    [DefaultValue(DefaultDebounceSeconds)]
    public int DebounceSeconds { get; set; } = DefaultDebounceSeconds;

    /// <summary>
    /// Per-user AniList settings kept in the plugin settings, keyed by Shoko
    /// username. A user's own user configuration wins over an entry here.
    /// </summary>
    [Display(Name = "Accounts", Description = "AniList settings per Shoko user, for when the Web UI cannot edit a user's own settings. A user's own 'tracker-sync' user configuration wins over an entry here. The Connect buttons and page always save to the user's own configuration.")]
    public List<AnilistAccount> Accounts { get; set; } = [];

    /// <summary>
    /// The ID of the AniList API client used by the Connect flow.
    /// </summary>
    [SectionName("Connect")]
    [Display(Name = "AniList client ID", Description = "From anilist.co/settings/developer. The client's redirect URL must be this server's callback, shown on the Connect page, exactly: for example https://shoko.example.com/plugin/tracker-sync/callback")]
    public string AnilistClientID { get; set; } = string.Empty;

    /// <summary>
    /// The secret of the AniList API client. Masked by Shoko.
    /// </summary>
    [SectionName("Connect")]
    [Display(Name = "AniList client secret")]
    [PasswordPropertyText]
    public string? AnilistClientSecret { get; set; }

    /// <summary>
    /// The ID of the MyAnimeList API client used by the Connect flow.
    /// </summary>
    [SectionName("Connect")]
    [Display(Name = "MyAnimeList client ID", Description = "From myanimelist.net/apiconfig (App Type: web). Its App Redirect URL must be the same callback as AniList's.")]
    public string MalClientID { get; set; } = string.Empty;

    /// <summary>
    /// The secret of the MyAnimeList API client. Masked by Shoko.
    /// </summary>
    [SectionName("Connect")]
    [Display(Name = "MyAnimeList client secret")]
    [PasswordPropertyText]
    public string? MalClientSecret { get; set; }

    /// <summary>
    /// The address the trackers send the browser back to, when it is not the
    /// address Shoko was opened on.
    /// </summary>
    [SectionName("Connect")]
    [Display(Name = "Callback base address", Description = "Leave empty to use the address Shoko was opened on (a reverse proxy's X-Forwarded-Proto/Host or Forwarded header is honoured; a public host defaults to https). Set it (for example http://192.168.1.10:8111) when the registered redirect URL uses another address than the one you open Shoko on.")]
    public string? CallbackBaseUrl { get; set; }

    /// <summary>
    /// The most MyAnimeList requests sent per minute, for all users together.
    /// </summary>
    [Display(Name = "MyAnimeList requests per minute", Description = "MyAnimeList does not document its limits; 60 (one a second) is gentle. Shared by all users.")]
    [Range(1, 60)]
    [DefaultValue(DefaultMalRequestsPerMinute)]
    public int MalRequestsPerMinute { get; set; } = DefaultMalRequestsPerMinute;

    /// <summary>
    /// Opens AniList's authorize page for the user pressing the button.
    /// </summary>
    [Display(Name = "Connect AniList")]
    [CustomAction(Theme = DisplayColorTheme.Primary, SectionName = "Connect")]
    public ConfigurationActionResult ConnectAnilist(ConfigurationActionContext<TrackerSyncConfiguration> context)
        => StartConnect(context, TrackerIDs.Anilist);

    /// <summary>
    /// Opens MyAnimeList's authorize page for the user pressing the button.
    /// </summary>
    [Display(Name = "Connect MyAnimeList")]
    [CustomAction(Theme = DisplayColorTheme.Primary, SectionName = "Connect")]
    public ConfigurationActionResult ConnectMyAnimeList(ConfigurationActionContext<TrackerSyncConfiguration> context)
        => StartConnect(context, TrackerIDs.MyAnimeList);

    // Connect binds the attempt to the browser with a cookie, which a settings action cannot set,
    // so the buttons open the Connect page, where Connect is pressed.
    private static ConfigurationActionResult StartConnect(ConfigurationActionContext<TrackerSyncConfiguration> context, string tracker)
    {
        if (context.User is not { } user)
            return new("Sign in to Shoko to connect a tracker.", DisplayColorTheme.Warning);
        try
        {
            var page = context.Uri is { IsAbsoluteUri: true } uri ? new Uri(uri, ConnectPagePath).ToString() : ConnectPagePath;
            var name = tracker == TrackerIDs.Anilist ? "AniList" : "MyAnimeList";
            return new ConfigurationActionResult
            {
                Messages = [new() { Message = $"The Connect page opens in a new tab: press Connect {name} there. It saves the token to {user.Username}'s own settings.", Theme = DisplayColorTheme.Primary }],
                Redirect = new ConfigurationActionRedirect { Location = page, OpenInNewTab = true },
            };
        }
        catch (Exception ex)
        {
            context.Logger.LogError(ex, "Unable to open the Connect page for {Tracker}.", tracker);
            return new("Unable to open the Connect page; see the log.", DisplayColorTheme.Danger);
        }
    }

    internal const string ConnectPagePath = "/plugin/tracker-sync/connect";

    internal const string DefaultMappingsUrl = "https://github.com/anibridge/anibridge-mappings/releases/download/v3/mappings.min.json";

    internal const int DefaultMappingsRefreshHours = 24;

    internal const int DefaultRequestsPerMinute = 25;

    internal const int MaxRequestsPerMinute = 30;

    /// <summary>
    /// The AniList limit in force: the setting, capped at
    /// <see cref="MaxRequestsPerMinute"/> (a value saved before the cap is
    /// brought down to it).
    /// </summary>
    internal int AnilistRequestsPerMinute => Math.Clamp(RequestsPerMinute, 1, MaxRequestsPerMinute);

    internal const int DefaultDebounceSeconds = 15;

    internal const int DefaultMalRequestsPerMinute = 60;

    internal OAuthCredentials CredentialsFor(string tracker) => tracker switch
    {
        TrackerIDs.Anilist => new(AnilistClientID ?? string.Empty, AnilistClientSecret),
        TrackerIDs.MyAnimeList => new(MalClientID ?? string.Empty, MalClientSecret),
        _ => throw new ArgumentOutOfRangeException(nameof(tracker)),
    };
}

/// <summary>
/// One Shoko user's AniList settings, kept in the plugin settings.
/// </summary>
public class AnilistAccount : AnilistUserSettings
{
    /// <summary>
    /// The Shoko username these settings belong to.
    /// </summary>
    [Display(Name = "Shoko username")]
    [Key]
    [Required]
    public string ShokoUsername { get; set; } = string.Empty;
}

/// <summary>
/// One Shoko user's tracker settings, kept per user by Shoko's user
/// configurations under the ID <c>tracker-sync</c>: AniList (from the base
/// class) and MyAnimeList. The Connect flow fills the tokens.
/// </summary>
[Display(Name = "Tracker Sync", Description = "Your AniList and MyAnimeList connections and switches. The Connect page fills the tokens.")]
public class TrackerSyncUserConfiguration : AnilistUserSettings, IUserConfiguration
{
    /// <summary>
    /// The user configuration's ID.
    /// </summary>
    public const string ID = "tracker-sync";

    /// <summary>
    /// The undo window a new user gets.
    /// </summary>
    public const int DefaultUndoWindowMinutes = 10;

    /// <summary>
    /// The undo windows the Connect page offers, in minutes; 0 is off.
    /// </summary>
    public static readonly IReadOnlyList<int> UndoWindowChoices = [0, 5, 10, 30, 60];

    /// <summary>
    /// The AniList account the token belongs to, set by the Connect flow.
    /// </summary>
    [Display(Name = "Connected AniList account")]
    [Visibility(DisplayVisibility.ReadOnly)]
    public string? AnilistName { get; set; }

    /// <summary>
    /// Why AniList was disconnected, when the plugin did it (AniList refused
    /// the token).
    /// </summary>
    [Display(Name = "AniList status")]
    [Visibility(DisplayVisibility.ReadOnly)]
    public string? AnilistStatus { get; set; }

    /// <summary>
    /// Whether this user's watches are sent to MyAnimeList.
    /// </summary>
    [Display(Name = "MyAnimeList: enabled")]
    [DefaultValue(false)]
    public bool MalEnabled { get; set; }

    /// <summary>
    /// When set, MyAnimeList is read and the update that would be sent is
    /// logged, but nothing is sent.
    /// </summary>
    [Display(Name = "MyAnimeList: dry run", Description = "Read the MyAnimeList entry and log the update that would be sent, without sending it.")]
    [DefaultValue(true)]
    public bool MalDryRun { get; set; } = true;

    /// <summary>
    /// The MyAnimeList access token. Set by the Connect flow; masked by Shoko.
    /// </summary>
    [Display(Name = "MyAnimeList access token", Description = "Set by Connect MyAnimeList. Refreshed by the plugin before it expires.")]
    [PasswordPropertyText]
    public string? MalAccessToken { get; set; }

    /// <summary>
    /// The MyAnimeList refresh token. Set by the Connect flow; masked by Shoko.
    /// </summary>
    [Display(Name = "MyAnimeList refresh token")]
    [PasswordPropertyText]
    public string? MalRefreshToken { get; set; }

    /// <summary>
    /// When the MyAnimeList access token expires.
    /// </summary>
    [Display(Name = "MyAnimeList token expires")]
    [Visibility(DisplayVisibility.ReadOnly)]
    public DateTimeOffset? MalTokenExpiresAt { get; set; }

    /// <summary>
    /// The MyAnimeList account the token belongs to, set by the Connect flow.
    /// </summary>
    [Display(Name = "Connected MyAnimeList account")]
    [Visibility(DisplayVisibility.ReadOnly)]
    public string? MalName { get; set; }

    /// <summary>
    /// Why MyAnimeList was disconnected, when the plugin did it, or why its
    /// token cannot be refreshed.
    /// </summary>
    [Display(Name = "MyAnimeList status")]
    [Visibility(DisplayVisibility.ReadOnly)]
    public string? MalStatus { get; set; }

    /// <summary>
    /// When MyAnimeList sync last went live (enabled, connected, dry run
    /// off). Only Sync my history sends watches from before it. Set by the plugin.
    /// </summary>
    [Display(Name = "MyAnimeList: live since", Description = "When dry run was turned off (or MyAnimeList connected with dry run off). Watches from before this are sent only by Sync my history.")]
    [Visibility(DisplayVisibility.ReadOnly)]
    public DateTimeOffset? MalLiveSince { get; set; }

    /// <summary>
    /// How many minutes after a sent change an unwatch undoes it on
    /// MyAnimeList; 0 is off.
    /// </summary>
    [Display(Name = "MyAnimeList: undo window (minutes)", Description = "Unwatching an episode this soon after the plugin sent its watch undoes that change on MyAnimeList. 0 turns it off. The Connect page offers 0, 5, 10, 30 and 60.")]
    [Range(0, 60)]
    [DefaultValue(DefaultUndoWindowMinutes)]
    public int MalUndoWindowMinutes { get; set; } = DefaultUndoWindowMinutes;

    /// <summary>
    /// Whether MyAnimeList can be synced: enabled and with a token.
    /// </summary>
    internal bool IsMalActive => MalEnabled && (!string.IsNullOrWhiteSpace(MalAccessToken) || !string.IsNullOrWhiteSpace(MalRefreshToken));

    /// <summary>
    /// Whether a tracker sends for real: on, connected and not a dry run.
    /// </summary>
    internal bool IsLive(string tracker) => tracker == TrackerIDs.Anilist ? IsActive && !DryRun : IsMalActive && !MalDryRun;

    /// <summary>
    /// A tracker's "live since".
    /// </summary>
    internal DateTimeOffset? GetLiveSince(string tracker) => tracker == TrackerIDs.Anilist ? LiveSince : MalLiveSince;

    /// <summary>
    /// A tracker's undo window in minutes.
    /// </summary>
    internal int GetUndoWindowMinutes(string tracker) => tracker == TrackerIDs.Anilist ? UndoWindowMinutes : MalUndoWindowMinutes;

    /// <summary>
    /// Keeps a tracker's "live since" in step with its switches: set to now
    /// when it goes live (or is live with none recorded), cleared when it is
    /// not live. <paramref name="wasLive"/> <c>false</c> forces a new time.
    /// </summary>
    /// <returns>The "live since" now in force.</returns>
    internal DateTimeOffset? UpdateLiveSince(string tracker, DateTimeOffset now, bool wasLive = true)
    {
        DateTimeOffset? value = IsLive(tracker) ? (wasLive ? GetLiveSince(tracker) ?? now : now) : null;
        if (tracker == TrackerIDs.Anilist)
            LiveSince = value;
        else
            MalLiveSince = value;
        return value;
    }
}

/// <summary>
/// The settings a user has for syncing to AniList.
/// </summary>
public abstract class AnilistUserSettings
{
    /// <summary>
    /// Whether this user's watches are sent to AniList.
    /// </summary>
    [Display(Name = "AniList: enabled")]
    [DefaultValue(false)]
    public bool Enabled { get; set; }

    /// <summary>
    /// When set, AniList is read and the update that would be sent is
    /// logged, but nothing is sent.
    /// </summary>
    [Display(Name = "AniList: dry run", Description = "Read the AniList entry and log the update that would be sent, without sending it.")]
    [DefaultValue(true)]
    public bool DryRun { get; set; } = true;

    /// <summary>
    /// The AniList access token (an implicit-grant token from an AniList API
    /// client). Masked by Shoko whenever it leaves the server.
    /// </summary>
    [Display(Name = "AniList access token", Description = "Set by Connect AniList, or pasted by hand: create an API client at anilist.co/settings/developer with redirect URL https://anilist.co/api/v2/oauth/pin, open https://anilist.co/api/v2/oauth/authorize?client_id=YOUR_ID&response_type=token and paste the token here. It lasts a year.")]
    [PasswordPropertyText]
    public string? AccessToken { get; set; }

    /// <summary>
    /// Whether watching a completed series again counts as a rewatch
    /// (AniList REPEATING, MyAnimeList is_rewatching), then completed with the
    /// rewatch count raised. Applies to both trackers.
    /// </summary>
    [Display(Name = "Sync rewatches", Description = "For both trackers. Watching episode 1 of a completed series again sets it to rewatching (AniList REPEATING, MyAnimeList 're-watching'); finishing it sets completed and adds one to the rewatch count.")]
    [DefaultValue(false)]
    public bool SyncRewatches { get; set; }

    /// <summary>
    /// Whether watching more episodes moves a paused or dropped entry back to
    /// watching. Off (the default) leaves its status alone; progress still
    /// goes up. Applies to both trackers.
    /// </summary>
    [Display(Name = "Resume paused/dropped shows when you watch more", Description = "For both trackers. On: watching more of a paused (on hold) or dropped anime moves it back to watching. Off: its status is left alone; progress still goes up.")]
    [DefaultValue(false)]
    public bool ResumePausedDropped { get; set; }

    /// <summary>
    /// Series never synced for this user, by AniDB anime ID, on both
    /// trackers. Set on the Connect page.
    /// </summary>
    [Display(Name = "Never sync these series (AniDB IDs)", Description = "For both trackers: watches of these AniDB anime are never sent, and their undos never run. The Connect page adds them from the recent syncs or by ID.")]
    public List<int> ExcludedAnidbIDs { get; set; } = [];

    /// <summary>
    /// Whether an entry the plugin adds is made private on AniList.
    /// </summary>
    [Display(Name = "Make new entries private", Description = "AniList: an entry the plugin adds to your list is marked private. Existing entries keep their setting. MyAnimeList has no private flag for list entries, so this does nothing there.")]
    [DefaultValue(false)]
    public bool MakeNewEntriesPrivate { get; set; }

    /// <summary>
    /// When AniList sync last went live (enabled, connected, dry run off).
    /// Only Sync my history sends watches from before it. Set by the plugin.
    /// </summary>
    [Display(Name = "AniList: live since", Description = "When dry run was turned off (or AniList connected with dry run off). Watches from before this are sent only by Sync my history.")]
    [Visibility(DisplayVisibility.ReadOnly)]
    public DateTimeOffset? LiveSince { get; set; }

    /// <summary>
    /// How many minutes after a sent change an unwatch undoes it on AniList;
    /// 0 is off.
    /// </summary>
    [Display(Name = "AniList: undo window (minutes)", Description = "Unwatching an episode this soon after the plugin sent its watch undoes that change on AniList. 0 turns it off. The Connect page offers 0, 5, 10, 30 and 60.")]
    [Range(0, 60)]
    [DefaultValue(TrackerSyncUserConfiguration.DefaultUndoWindowMinutes)]
    public int UndoWindowMinutes { get; set; } = TrackerSyncUserConfiguration.DefaultUndoWindowMinutes;

    /// <summary>
    /// Whether the settings can send anything: enabled and with a token.
    /// </summary>
    internal bool IsActive => Enabled && !string.IsNullOrWhiteSpace(AccessToken);

    /// <summary>
    /// The AniList account these settings describe.
    /// </summary>
    internal TrackerAccount ToAnilistAccount(DateTimeOffset? liveSince)
        => new(AccessToken!, DryRun, SyncRewatches, UndoWindow(UndoWindowMinutes), liveSince, ResumePausedDropped, MakeNewEntriesPrivate) { Excluded = ExcludedSet };

    /// <summary>The never-sync list as a set.</summary>
    internal IReadOnlySet<int> ExcludedSet => new HashSet<int>(ExcludedAnidbIDs ?? []);

    /// <summary>
    /// The undo window, from minutes kept in the settings.
    /// </summary>
    internal static TimeSpan UndoWindow(int minutes) => TimeSpan.FromMinutes(Math.Clamp(minutes, 0, 60));
}
