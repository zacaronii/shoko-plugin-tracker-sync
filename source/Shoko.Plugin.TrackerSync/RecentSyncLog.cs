// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// One line of a user's recent syncs, for the Connect page. Never carries a
/// token.
/// </summary>
/// <param name="At">When the sync ran.</param>
/// <param name="Tracker">The tracker's name.</param>
/// <param name="Series">The series' name.</param>
/// <param name="AnidbID">The series' AniDB anime ID, for excluding it.</param>
/// <param name="Episode">The episode, as shown (S1 for a special).</param>
/// <param name="Result">What happened.</param>
public sealed record RecentSync(DateTimeOffset At, string Tracker, string Series, int AnidbID, string Episode, string Result);

/// <summary>
/// The last few syncs of each user, kept in memory for the Connect page.
/// </summary>
public sealed class RecentSyncLog
{
    /// <summary>How many lines are kept per user.</summary>
    public const int PerUser = 20;

    private readonly Lock _lock = new();

    private readonly Dictionary<int, LinkedList<RecentSync>> _byUser = [];

    /// <summary>Adds a line for a user, dropping the oldest past <see cref="PerUser"/>.</summary>
    public void Add(int userID, RecentSync line)
    {
        lock (_lock)
        {
            if (!_byUser.TryGetValue(userID, out var lines))
                _byUser[userID] = lines = new();
            lines.AddFirst(line);
            while (lines.Count > PerUser)
                lines.RemoveLast();
        }
    }

    /// <summary>A user's lines, newest first.</summary>
    public IReadOnlyList<RecentSync> Get(int userID)
    {
        lock (_lock)
            return _byUser.TryGetValue(userID, out var lines) ? [.. lines] : [];
    }

    /// <summary>The name a line gave an AniDB anime, if any.</summary>
    public string? NameOf(int userID, int anidbID)
    {
        lock (_lock)
            return _byUser.TryGetValue(userID, out var lines) ? lines.FirstOrDefault(l => l.AnidbID == anidbID)?.Series : null;
    }

    /// <summary>How an outcome reads on the Connect page.</summary>
    public static string Describe(SyncOutcome outcome) => outcome switch
    {
        SyncOutcome.Inactive => "not connected or off",
        SyncOutcome.NoTarget => "no matching entry; skipped",
        SyncOutcome.NotOnTracker => "the mapped anime is not on the tracker",
        SyncOutcome.UpToDate => "up to date (or left alone)",
        SyncOutcome.DryRun => "dry run: would have updated",
        SyncOutcome.Sent => "updated",
        SyncOutcome.BeforeLive => "watched before live sync; not sent",
        SyncOutcome.Undone => "undone",
        SyncOutcome.LeftAlone => "changed on the tracker since; left alone",
        SyncOutcome.Excluded => "excluded; never synced",
        _ => outcome.ToString(),
    };
}
