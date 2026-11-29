// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.AnilistSync;

/// <summary>
/// Reads what the sync needs out of Shoko.
/// </summary>
public static class ShokoAdapter
{
    /// <summary>The metadata source value the AniList metadata plugin links with.</summary>
    public const string AnilistSourceValue = "anilist";

    /// <summary>
    /// Whether a saved episode is a watch the sync cares about: a regular
    /// episode newly or again watched, not an import, an unwatch or a
    /// favorite, tag or rating change.
    /// </summary>
    public static bool IsWatchEvent(EpisodeUserDataSavedEventArgs e)
    {
        if (e.IsImport || e.Reason.HasFlag(EpisodeUserDataSaveReason.Import))
            return false;
        if ((e.Reason & (EpisodeUserDataSaveReason.LastPlayedAt | EpisodeUserDataSaveReason.PlaybackCount)) is 0)
            return false;
        if (!(e.UserData.LastPlayedAt.HasValue || e.UserData.PlaybackCount > 0))
            return false;
        return e.Episode.Type is EpisodeType.Episode;
    }

    /// <summary>
    /// The user's effective settings: their own <c>anilist-sync</c> user
    /// configuration when it holds a token, else the plugin settings' entry
    /// for their username, else <c>null</c>.
    /// </summary>
    public static AnilistUserSettings? ResolveSettings(string username, AnilistSyncUserConfiguration? own, AnilistSyncConfiguration config)
    {
        if (own is not null && !string.IsNullOrWhiteSpace(own.AccessToken))
            return own;
        return config.Accounts.FirstOrDefault(a => string.Equals(a.ShokoUsername.Trim(), username, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Shoko's AniList links for a series, best first.
    /// </summary>
    public static IReadOnlyList<int> GetLinkedAnilistIDs(IShokoSeries series)
    {
        IEnumerable<IMetadataCrossReference> links = series.MetadataSeriesCrossReferences;
        links = links.Concat(series.MetadataMovieCrossReferences);
        return [.. links
            .Where(link => link.Source.Value == AnilistSourceValue && link.ProviderID is not null)
            .OrderBy(link => link.Ordering)
            .Select(link => link.ProviderID!.TryGetNumericID<int>(out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()];
    }

    /// <summary>
    /// What the user has watched of a series, with the episode that started
    /// the sync.
    /// </summary>
    public static SeriesSnapshot BuildSnapshot(IShokoSeries series, IShokoEpisode trigger, IUser user, IUserDataService userData)
    {
        var watched = new Dictionary<int, DateTime?>();
        foreach (var episode in series.Episodes)
        {
            if (episode.Type is not EpisodeType.Episode)
                continue;
            var data = userData.GetEpisodeUserData(episode, user);
            if (data.LastPlayedAt.HasValue || data.PlaybackCount > 0)
                watched[episode.EpisodeNumber] = data.LastPlayedAt;
        }

        var triggerData = userData.GetEpisodeUserData(trigger, user);
        return new SeriesSnapshot(
            series.Title,
            series.AnidbAnimeID,
            GetLinkedAnilistIDs(series),
            watched,
            trigger.EpisodeNumber,
            triggerData.PlaybackCount > 1
        );
    }
}
