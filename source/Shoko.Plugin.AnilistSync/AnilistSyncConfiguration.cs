// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Shoko.Abstractions.Config;

namespace Shoko.Plugin.AnilistSync;

/// <summary>
/// The plugin's server-wide settings, shown under the plugin in Shoko's
/// settings. Each user's own AniList settings live in
/// <see cref="AnilistSyncUserConfiguration"/>; <see cref="Accounts"/> is the
/// same thing kept here, for servers whose Web UI cannot edit user
/// configurations yet.
/// </summary>
[Display(Name = "AniList Sync")]
public class AnilistSyncConfiguration : IPluginConfiguration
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
    [Display(Name = "Use Shoko's AniList links", Description = "When the AniList metadata plugin has linked a series to AniList, use that link first.")]
    [DefaultValue(true)]
    public bool UseShokoLinks { get; set; } = true;

    /// <summary>
    /// The most AniList requests sent per minute, for all users together.
    /// </summary>
    [Display(Name = "AniList requests per minute", Description = "AniList allows about 90 a minute and sometimes fewer; 30 is polite. Shared by all users.")]
    [Range(1, 90)]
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
    [Display(Name = "Accounts", Description = "AniList settings per Shoko user, for when the Web UI cannot edit a user's own settings. A user's own 'anilist-sync' user configuration wins over an entry here.")]
    public List<AnilistAccount> Accounts { get; set; } = [];

    internal const string DefaultMappingsUrl = "https://github.com/anibridge/anibridge-mappings/releases/download/v3/mappings.min.json";

    internal const int DefaultMappingsRefreshHours = 24;

    internal const int DefaultRequestsPerMinute = 30;

    internal const int DefaultDebounceSeconds = 15;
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
    [Required]
    public string ShokoUsername { get; set; } = string.Empty;
}

/// <summary>
/// One Shoko user's AniList settings, kept per user by Shoko's user
/// configurations under the ID <c>anilist-sync</c>.
/// </summary>
[Display(Name = "AniList Sync")]
public class AnilistSyncUserConfiguration : AnilistUserSettings, IUserConfiguration
{
    /// <summary>
    /// The user configuration's ID.
    /// </summary>
    public const string ID = "anilist-sync";
}

/// <summary>
/// The settings a user has for syncing to AniList.
/// </summary>
public abstract class AnilistUserSettings
{
    /// <summary>
    /// Whether this user's watches are sent to AniList.
    /// </summary>
    [Display(Name = "Enabled")]
    [DefaultValue(false)]
    public bool Enabled { get; set; }

    /// <summary>
    /// When set, AniList is read and the update that would be sent is
    /// logged, but nothing is sent.
    /// </summary>
    [Display(Name = "Dry run", Description = "Read the AniList entry and log the update that would be sent, without sending it.")]
    [DefaultValue(true)]
    public bool DryRun { get; set; } = true;

    /// <summary>
    /// The AniList access token (an implicit-grant token from an AniList API
    /// client). Masked by Shoko whenever it leaves the server.
    /// </summary>
    [Display(Name = "AniList access token", Description = "Create an API client at anilist.co/settings/developer with redirect URL https://anilist.co/api/v2/oauth/pin, open https://anilist.co/api/v2/oauth/authorize?client_id=YOUR_ID&response_type=token and paste the token here. It lasts a year.")]
    [PasswordPropertyText]
    public string? AccessToken { get; set; }

    /// <summary>
    /// Whether watching a completed series again counts as a rewatch on
    /// AniList (REPEATING, then COMPLETED with the repeat count raised).
    /// </summary>
    [Display(Name = "Sync rewatches", Description = "Watching episode 1 of a completed series again sets it to REPEATING; finishing it sets COMPLETED and adds one to the rewatch count.")]
    [DefaultValue(false)]
    public bool SyncRewatches { get; set; }

    /// <summary>
    /// Whether the settings can send anything: enabled and with a token.
    /// </summary>
    internal bool IsActive => Enabled && !string.IsNullOrWhiteSpace(AccessToken);
}
