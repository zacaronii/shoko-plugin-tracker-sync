// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Events;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.TrackerSync;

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
    /// <remarks>
    /// Watched means a last played time, as in Shoko's own watched counts and
    /// Web UI. Shoko's unwatch clears the last played time but keeps the play
    /// count, so a play count alone is not a watch.
    /// </remarks>
    public static bool IsWatchEvent(EpisodeUserDataSavedEventArgs e)
    {
        if (e.IsImport || e.Reason.HasFlag(EpisodeUserDataSaveReason.Import))
            return false;
        if ((e.Reason & (EpisodeUserDataSaveReason.LastPlayedAt | EpisodeUserDataSaveReason.PlaybackCount)) is 0)
            return false;
        if (!e.UserData.LastPlayedAt.HasValue)
            return false;
        return ScopeOf(e.Episode) is not null;
    }

    /// <summary>
    /// The mapping scope of an episode: regular episodes and specials have
    /// one; credits, trailers, parodies and others are never synced.
    /// </summary>
    public static EpisodeScope? ScopeOf(IShokoEpisode episode) => episode.Type switch
    {
        EpisodeType.Episode => EpisodeScope.Regular,
        EpisodeType.Special => EpisodeScope.Special,
        _ => null,
    };

    /// <summary>
    /// Whether a saved episode is an unwatch: a regular episode whose last
    /// played time was cleared, not by an import.
    /// </summary>
    public static bool IsUnwatchEvent(EpisodeUserDataSavedEventArgs e)
    {
        if (e.IsImport || e.Reason.HasFlag(EpisodeUserDataSaveReason.Import))
            return false;
        if (!e.Reason.HasFlag(EpisodeUserDataSaveReason.LastPlayedAt) || e.UserData.LastPlayedAt.HasValue)
            return false;
        return ScopeOf(e.Episode) is not null;
    }

    /// <summary>
    /// The user's effective settings: their own <c>tracker-sync</c> user
    /// configuration when it holds a token, else the plugin settings' entry
    /// for their username, else <c>null</c>.
    /// </summary>
    public static AnilistUserSettings? ResolveSettings(string username, TrackerSyncUserConfiguration? own, TrackerSyncConfiguration config)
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

    /// <summary>The metadata source value of MyAnimeList IDs.</summary>
    public const string MalSourceValue = "mal";

    /// <summary>
    /// The MyAnimeList IDs on the AniList entries Shoko links a series to
    /// (the cross-source IDs Shoko keeps with its AniList data, as of its
    /// last refresh), best first.
    /// </summary>
    public static IReadOnlyList<int> GetLinkedMalIDs(IShokoSeries series)
    {
        IEnumerable<IMetadataCrossReference> links = series.MetadataSeriesCrossReferences;
        links = links.Concat(series.MetadataMovieCrossReferences);
        return [.. links
            .Where(link => link.Source.Value == AnilistSourceValue)
            .OrderBy(link => link.Ordering)
            .Select(link => link.Provider)
            .OfType<IWithCrossSources>()
            .SelectMany(entry => entry.CrossSourceIDs)
            .Where(id => id.Source.Value == MalSourceValue)
            .Select(id => id.TryGetNumericID<int>(out var mal) ? mal : 0)
            .Where(mal => mal > 0)
            .Distinct()];
    }

    /// <summary>
    /// A Shoko time (stored as local time) as UTC.
    /// </summary>
    public static DateTimeOffset? ToUtc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Utc } utc => new DateTimeOffset(utc),
        { } local => new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)).ToUniversalTime(),
    };

    /// <summary>
    /// What the user has watched of a series, with the episode that started
    /// the sync.
    /// </summary>
    /// <param name="series">The series.</param>
    /// <param name="trigger">The episode whose watch started the sync.</param>
    /// <param name="user">The user.</param>
    /// <param name="userData">Shoko's user data.</param>
    /// <param name="rewatchedEpisodeIDs">The Shoko episodes whose save in this sync was a rewatch (<see cref="PluginStateStore.ObservePlay"/>); a play count alone never makes one.</param>
    /// <param name="seen">Told each episode's user data as it is read.</param>
    public static SeriesSnapshot BuildSnapshot(IShokoSeries series, IShokoEpisode trigger, IUser user, IUserDataService userData, IReadOnlySet<int>? rewatchedEpisodeIDs = null, Action<IShokoEpisode, IEpisodeUserData>? seen = null)
    {
        rewatchedEpisodeIDs ??= new HashSet<int>();
        var rewatched = new HashSet<int>();
        var scope = ScopeOf(trigger) ?? EpisodeScope.Regular;
        var watched = new Dictionary<int, DateTime?>();
        var other = new HashSet<int>();
        foreach (var episode in series.Episodes)
        {
            if (ScopeOf(episode) is not { } its)
                continue;
            if (its != scope)
            {
                if (userData.GetEpisodeUserData(episode, user).LastPlayedAt.HasValue)
                    other.Add(episode.EpisodeNumber);
                continue;
            }

            var data = userData.GetEpisodeUserData(episode, user);
            seen?.Invoke(episode, data);
            if (data.LastPlayedAt.HasValue)
            {
                watched[episode.EpisodeNumber] = data.LastPlayedAt;
                if (rewatchedEpisodeIDs.Contains(episode.LocalID))
                    rewatched.Add(episode.EpisodeNumber);
            }
        }

        var triggerData = userData.GetEpisodeUserData(trigger, user);
        return new SeriesSnapshot(
            series.Title,
            series.AnidbAnimeID,
            GetLinkedAnilistIDs(series),
            watched,
            trigger.EpisodeNumber,
            triggerData.LastPlayedAt.HasValue && rewatchedEpisodeIDs.Contains(trigger.LocalID),
            ToUtc(triggerData.LastPlayedAt),
            scope
        ) { Rewatched = rewatched, WatchedOther = other, LinkedMalIDs = GetLinkedMalIDs(series) };
    }
}
