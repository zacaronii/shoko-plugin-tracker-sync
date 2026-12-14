// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// A list status, in AniList's terms; another tracker maps its own onto these.
/// </summary>
public enum ListStatus
{
    /// <summary>Watching.</summary>
    Current,
    /// <summary>Plan to watch.</summary>
    Planning,
    /// <summary>Finished.</summary>
    Completed,
    /// <summary>Dropped.</summary>
    Dropped,
    /// <summary>On hold.</summary>
    Paused,
    /// <summary>Rewatching.</summary>
    Repeating,
}

/// <summary>
/// A date on a list entry; any part may be missing.
/// </summary>
public sealed record FuzzyDate(int? Year, int? Month, int? Day)
{
    /// <summary>A date with no parts.</summary>
    public static FuzzyDate None { get; } = new(null, null, null);

    /// <summary>Whether no part is set.</summary>
    public bool IsEmpty => Year is null && Month is null && Day is null;

    /// <summary>A full date.</summary>
    public static FuzzyDate From(DateTime date) => new(date.Year, date.Month, date.Day);

    /// <inheritdoc/>
    public override string ToString() => IsEmpty ? "none" : $"{Year?.ToString("D4") ?? "????"}-{Month?.ToString("D2") ?? "??"}-{Day?.ToString("D2") ?? "??"}";
}

/// <summary>
/// The token owner's list entry for an anime on a tracker.
/// </summary>
/// <param name="Status">The list status; <c>null</c> when the tracker sent one the plugin does not know.</param>
/// <param name="Progress">Episodes watched.</param>
/// <param name="Repeat">Times rewatched.</param>
/// <param name="StartedAt">The start date.</param>
/// <param name="CompletedAt">The completion date.</param>
/// <param name="ID">The list entry's own ID, where the tracker has one (AniList); deleting the entry needs it.</param>
public sealed record TrackerEntry(ListStatus? Status, int Progress, int Repeat, FuzzyDate StartedAt, FuzzyDate CompletedAt, int? ID = null)
{
    /// <summary>
    /// Whether the entry carries something only the user puts there: a
    /// score, notes, tags or comments. The plugin never sends those, so an
    /// entry that has one is never deleted. Read with a single anime only.
    /// </summary>
    public bool HasUserMarks { get; init; }

    /// <summary>
    /// When the entry was last changed on the tracker, by anyone;
    /// <c>null</c> when not told. Read with a single anime only.
    /// </summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>The status and progress, for the log.</summary>
    public string Describe() => $"{(Status is { } s ? s.ToString().ToUpperInvariant() : "no status")} at {Progress}";
}

/// <summary>
/// An anime on a tracker, with its episode count and the token owner's entry, if any.
/// </summary>
/// <param name="ID">The tracker's anime ID.</param>
/// <param name="Episodes">The episode count, when known.</param>
/// <param name="Entry">The token owner's list entry.</param>
/// <param name="Airing">Whether the anime is still airing or not yet aired (AniList RELEASING or NOT_YET_RELEASED, MyAnimeList currently_airing or not_yet_aired); such an entry is never set completed.</param>
public sealed record TrackerMedia(int ID, int? Episodes, TrackerEntry? Entry, bool Airing = false);

/// <summary>
/// The fields to set on a list entry; <c>null</c> fields are left alone. There
/// is no score, notes, custom list or hidden field on purpose.
/// <see cref="FuzzyDate.None"/> as a date clears it (only the undo does that).
/// </summary>
/// <param name="MediaID">The tracker's anime ID.</param>
/// <param name="Status">The new status.</param>
/// <param name="Progress">The new progress.</param>
/// <param name="Repeat">The new rewatch count.</param>
/// <param name="StartedAt">The start date to set.</param>
/// <param name="CompletedAt">The completion date to set.</param>
/// <param name="Private">AniList only: <c>true</c> makes a new entry private; only ever set on an entry the update creates.</param>
public sealed record EntryUpdate(int MediaID, ListStatus? Status = null, int? Progress = null, int? Repeat = null, FuzzyDate? StartedAt = null, FuzzyDate? CompletedAt = null, bool? Private = null)
{
    /// <inheritdoc/>
    public override string ToString()
    {
        var parts = new List<string> { $"mediaId={MediaID}" };
        if (Status is { } status)
            parts.Add($"status={status.ToString().ToUpperInvariant()}");
        if (Progress is { } progress)
            parts.Add($"progress={progress}");
        if (Repeat is { } repeat)
            parts.Add($"repeat={repeat}");
        if (StartedAt is { } started)
            parts.Add($"startedAt={started}");
        if (CompletedAt is { } completed)
            parts.Add($"completedAt={completed}");
        if (Private is { } isPrivate)
            parts.Add($"private={(isPrivate ? "true" : "false")}");
        return string.Join(", ", parts);
    }
}

/// <summary>
/// The IDs of the trackers, as used in the mapping file and in routes.
/// </summary>
public static class TrackerIDs
{
    /// <summary>AniList.</summary>
    public const string Anilist = "anilist";

    /// <summary>MyAnimeList.</summary>
    public const string MyAnimeList = "mal";
}

/// <summary>
/// The one seam to a list tracker: find an anime by the tracker's ID with the
/// user's entry, and write progress and status. <see cref="AnilistClient"/>
/// and <see cref="MalClient"/> implement it; the watch rules and the queue
/// know nothing else about the tracker.
/// </summary>
public interface ITrackerService
{
    /// <summary>
    /// The tracker's name, for the log.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// The tracker's ID (<see cref="TrackerIDs"/>), which is also its
    /// provider prefix in the mapping file.
    /// </summary>
    string ID => TrackerIDs.Anilist;

    /// <summary>
    /// Reads an anime and the token owner's entry for it.
    /// </summary>
    /// <returns>The anime, or <c>null</c> when the tracker has no anime with that ID.</returns>
    /// <exception cref="TrackerException">The request failed.</exception>
    Task<TrackerMedia?> GetMediaAsync(string token, int mediaID, CancellationToken cancellationToken);

    /// <summary>
    /// Creates or updates the token owner's entry for an anime.
    /// </summary>
    /// <exception cref="TrackerException">The request failed.</exception>
    Task SaveEntryAsync(string token, EntryUpdate update, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the token owner's entry for an anime. Only the undo of an
    /// entry the plugin itself created does this.
    /// </summary>
    /// <param name="token">The access token.</param>
    /// <param name="media">The anime, as just read, with its entry.</param>
    /// <param name="cancellationToken">Stops the request.</param>
    /// <exception cref="TrackerException">The request failed.</exception>
    Task DeleteEntryAsync(string token, TrackerMedia media, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the token owner's whole anime list in as few requests as the
    /// tracker allows, for "Sync my history": each anime on it, with its
    /// episode count, airing state and the entry.
    /// </summary>
    /// <returns>The anime on the list, by the tracker's anime ID.</returns>
    /// <exception cref="TrackerException">The request failed.</exception>
    Task<IReadOnlyDictionary<int, TrackerMedia>> GetListAsync(string token, CancellationToken cancellationToken);

    /// <summary>
    /// Reads several anime that are not on the token owner's list, for their
    /// episode count and airing state. One request each unless the tracker
    /// can read several at once (AniList can).
    /// </summary>
    /// <returns>The anime the tracker has, by ID; a missing one is not on the tracker.</returns>
    /// <exception cref="TrackerException">A request failed.</exception>
    async Task<IReadOnlyDictionary<int, TrackerMedia>> GetMediaInfoAsync(string token, IReadOnlyCollection<int> mediaIDs, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, TrackerMedia>();
        foreach (var id in mediaIDs.Distinct())
        {
            if (await GetMediaAsync(token, id, cancellationToken).ConfigureAwait(false) is { } media)
                result[id] = media;
        }

        return result;
    }
}

/// <summary>
/// A tracker request failed.
/// </summary>
/// <param name="message">What failed.</param>
/// <param name="isTransient">Whether trying again later may work.</param>
public class TrackerException(string message, bool isTransient) : Exception(message)
{
    /// <summary>Whether trying again later may work.</summary>
    public bool IsTransient { get; } = isTransient;

    /// <summary>Whether the tracker as a whole did not answer (unreachable, server errors, rate limit), so that asking it something else now is no use either.</summary>
    public bool TrackerDown { get; init; }
}

/// <summary>
/// The tracker refused the access token. Not transient: a refresh or a new
/// connection is needed.
/// </summary>
/// <param name="message">What failed.</param>
public class TrackerAuthException(string message) : TrackerException(message, isTransient: false);

/// <summary>
/// The tracker refused the plugin's own API client (its ID or secret), or
/// none is set. An admin has to fix that; the user's tokens are still good,
/// so trying again later may work.
/// </summary>
/// <param name="message">What failed.</param>
public sealed class TrackerClientException(string message) : TrackerException(message, isTransient: true);

/// <summary>
/// Tells answers that may pass from those that will not change.
/// </summary>
internal static class HttpFailure
{
    /// <summary>
    /// Whether an HTTP status may pass: a server error, a timeout, a rate
    /// limit, or a 403, which both trackers (and the firewalls in front of
    /// them) also answer with while they are down or blocking for a while.
    /// </summary>
    public static bool MayPass(int status) => status is 403 or 408 or 425 or 429 or >= 500;
}

/// <summary>
/// One user's account on one tracker, as a sync needs it.
/// </summary>
/// <param name="Token">The access token. Never logged.</param>
/// <param name="DryRun">Read and log, but send nothing.</param>
/// <param name="SyncRewatches">Whether rewatches are synced.</param>
/// <param name="UndoWindow">How soon after a sent change an unwatch undoes it; zero is off.</param>
/// <param name="LiveSince">When live sync was turned on; nothing watched before it is sent live.</param>
/// <param name="ResumePausedDropped">Whether watching more moves a paused or dropped entry back to watching.</param>
/// <param name="MakeNewEntriesPrivate">Whether an entry the plugin creates is made private (AniList only).</param>
public sealed record TrackerAccount(string Token, bool DryRun, bool SyncRewatches, TimeSpan UndoWindow = default, DateTimeOffset? LiveSince = null, bool ResumePausedDropped = false, bool MakeNewEntriesPrivate = false)
{
    /// <summary>The AniDB anime IDs the user never wants synced.</summary>
    public IReadOnlySet<int> Excluded { get; init; } = new HashSet<int>();

    /// <summary>The rule options for this account.</summary>
    public PlanOptions Options => new(SyncRewatches, ResumePausedDropped, MakeNewEntriesPrivate);

    /// <inheritdoc/>
    public override string ToString() => $"TrackerAccount {{ DryRun = {DryRun}, SyncRewatches = {SyncRewatches}, ResumePausedDropped = {ResumePausedDropped}, UndoWindow = {UndoWindow}, LiveSince = {LiveSince} }}";
}

/// <summary>
/// A user's choices that change what the rules send.
/// </summary>
/// <param name="SyncRewatches">Whether rewatches are synced.</param>
/// <param name="ResumePausedDropped">Whether watching more moves a paused or dropped entry back to watching; off leaves its status alone.</param>
/// <param name="MakeNewEntriesPrivate">Whether an entry the plugin creates is made private (AniList; MyAnimeList has no such flag).</param>
public sealed record PlanOptions(bool SyncRewatches = false, bool ResumePausedDropped = false, bool MakeNewEntriesPrivate = false);
