// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// What the plugin keeps between restarts, in one JSON file in its data
/// folder: the jobs still waiting (or waiting for a retry), what it last saw
/// of each watched episode (for telling a rewatch from a re-mark), the
/// undos that must stick, and the furthest each tracker entry was sent (so
/// "Sync my history" never sends anything twice). Changes are kept in memory and written with
/// <see cref="Flush"/>, through a temporary file that replaces the old one,
/// so a crash mid-write never leaves a broken file. A missing file starts
/// empty; so does one that cannot be read, which is kept under another name
/// first and never written over. Never throws.
/// </summary>
public sealed class PluginStateStore
{
    /// <summary>How long an undo is remembered when nothing changes.</summary>
    public static readonly TimeSpan UndoneLifetime = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string? _file;

    private readonly ILogger _logger;

    private readonly Lock _lock = new();

    private StateFile _state;

    private bool _dirty;

    // The file could not be read nor moved aside: nothing is written over it.
    private bool _unread;

    private readonly Action<TimeSpan> _wait;

    /// <summary>
    /// Opens the store.
    /// </summary>
    /// <param name="file">The file; <c>null</c> keeps everything in memory only.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="wait">Waits before a file that cannot be opened is tried again; <see cref="Thread.Sleep(TimeSpan)"/> unless a test swaps it.</param>
    public PluginStateStore(string? file, ILogger logger, Action<TimeSpan>? wait = null)
    {
        _wait = wait ?? Thread.Sleep;
        _file = file;
        _logger = logger;
        _state = Read();
    }

    /// <summary>A store that never touches the disk.</summary>
    public static PluginStateStore InMemory(ILogger logger) => new(null, logger);

    // ---- Plays ------------------------------------------------------------

    /// <summary>
    /// Records a save of an episode's watch state and says whether it is a
    /// rewatch: the episode was watched when the plugin last saw it, and its
    /// play count went up since. Shoko's unwatch keeps the play count, so a
    /// mark, unmark and mark again is not a rewatch. An episode the plugin
    /// never saw before is never taken for a rewatch.
    /// </summary>
    /// <param name="userID">The Shoko user.</param>
    /// <param name="episodeID">The Shoko episode.</param>
    /// <param name="watched">Whether the episode is watched now (has a last played time).</param>
    /// <param name="playbackCount">Its play count now.</param>
    /// <returns>Whether this save is a rewatch.</returns>
    public bool ObservePlay(int userID, int episodeID, bool watched, int playbackCount)
    {
        lock (_lock)
        {
            var key = $"{userID}:{episodeID}";
            var seen = _state.Plays.GetValueOrDefault(key);
            var repeat = watched && seen is { Watched: true } && playbackCount > seen.PlaybackCount && playbackCount > 1;
            if (seen is null || seen.Watched != watched || seen.PlaybackCount != playbackCount)
            {
                _state.Plays[key] = new PlayRecord { Watched = watched, PlaybackCount = playbackCount };
                _dirty = true;
            }

            return repeat;
        }
    }

    /// <summary>
    /// Records what a sync read of an episode, without deciding anything:
    /// fills in episodes the plugin had not seen, so a later rewatch of them
    /// can be told apart.
    /// </summary>
    public void SeedPlay(int userID, int episodeID, bool watched, int playbackCount)
    {
        lock (_lock)
        {
            var key = $"{userID}:{episodeID}";
            if (_state.Plays.ContainsKey(key))
                return;
            _state.Plays[key] = new PlayRecord { Watched = watched, PlaybackCount = playbackCount };
            _dirty = true;
        }
    }

    // ---- Jobs -------------------------------------------------------------

    /// <summary>The jobs saved at the last flush.</summary>
    public IReadOnlyList<SavedJob> Jobs
    {
        get
        {
            lock (_lock)
                return [.. _state.Jobs];
        }
    }

    /// <summary>Replaces the saved jobs.</summary>
    public void SetJobs(IEnumerable<SavedJob> jobs)
    {
        lock (_lock)
        {
            _state.Jobs = [.. jobs];
            _dirty = true;
        }
    }

    // ---- Undos that stick -------------------------------------------------

    /// <summary>
    /// Records that the plugin undid a change on an entry, with Shoko's
    /// watched state of the series as it was then.
    /// </summary>
    public void RecordUndo(int userID, string tracker, int mediaID, int undoneProgress, string watchedState, DateTimeOffset now)
    {
        lock (_lock)
        {
            _state.Undone[$"{userID}:{tracker}:{mediaID}"] = new UndoRecord { Progress = undoneProgress, WatchedState = watchedState, At = now };
            _dirty = true;
        }
    }

    /// <summary>
    /// The undo recorded for an entry, while Shoko's watched state is still
    /// what it was then; a changed state (or an old record) forgets it.
    /// </summary>
    /// <returns>The undone progress; <c>null</c> when there is no undo to honour.</returns>
    public int? ActiveUndo(int userID, string tracker, int mediaID, string watchedState, DateTimeOffset now)
    {
        lock (_lock)
        {
            var key = $"{userID}:{tracker}:{mediaID}";
            if (!_state.Undone.TryGetValue(key, out var record))
                return null;
            if (record.WatchedState == watchedState && now - record.At < UndoneLifetime)
                return record.Progress;
            _state.Undone.Remove(key);
            _dirty = true;
            return null;
        }
    }

    // ---- Sent ---------------------------------------------------------------

    /// <summary>
    /// Records that the plugin sent a change to a tracker entry (live, or by
    /// "Sync my history"). Keeps the furthest progress and status sent.
    /// </summary>
    public void RecordSent(int userID, string tracker, int mediaID, ListStatus? status, int progress, DateTimeOffset now)
    {
        lock (_lock)
        {
            var key = $"{userID}:{tracker}:{mediaID}";
            var old = _state.Sent.GetValueOrDefault(key);
            _state.Sent[key] = new SentRecord
            {
                Progress = Math.Max(progress, old?.Progress ?? 0),
                Status = old?.Status is { } was && (status is null || HistorySync.Rank(was) > HistorySync.Rank(status.Value)) ? was : status ?? old?.Status,
                At = now,
            };
            _dirty = true;
        }
    }

    /// <summary>The furthest the plugin sent to a tracker entry; <c>null</c> when it never sent anything there.</summary>
    public (ListStatus? Status, int Progress)? LastSent(int userID, string tracker, int mediaID)
    {
        lock (_lock)
            return _state.Sent.TryGetValue($"{userID}:{tracker}:{mediaID}", out var record) ? (record.Status, record.Progress) : null;
    }

    // ---- Rewatches counted ------------------------------------------------

    /// <summary>
    /// Records that a rewatch is about to be counted on a tracker entry, so
    /// trying again after a lost answer does not count it twice.
    /// </summary>
    /// <param name="userID">The Shoko user.</param>
    /// <param name="tracker">The tracker.</param>
    /// <param name="mediaID">The tracker's anime ID.</param>
    /// <param name="watchedAt">When the rewatch of the entry's first episode was watched; tells one rewatch from the next.</param>
    /// <param name="count">The rewatch count sent.</param>
    public void RecordRewatch(int userID, string tracker, int mediaID, DateTimeOffset watchedAt, int count)
    {
        lock (_lock)
        {
            _state.Rewatches[$"{userID}:{tracker}:{mediaID}"] = new RewatchRecord { WatchedAt = watchedAt, Count = count };
            _dirty = true;
        }
    }

    /// <summary>The rewatch count sent for that same rewatch; <c>null</c> when none was.</summary>
    public int? CountedRewatch(int userID, string tracker, int mediaID, DateTimeOffset watchedAt)
    {
        lock (_lock)
            return _state.Rewatches.TryGetValue($"{userID}:{tracker}:{mediaID}", out var record) && record.WatchedAt == watchedAt ? record.Count : null;
    }

    // ---- Missed (no matching entry) -----------------------------------------

    /// <summary>How long a series with no matching entry is checked again before it is given up.</summary>
    public static readonly TimeSpan MissedLifetime = TimeSpan.FromDays(30);

    /// <summary>How often a series with no matching entry is checked again.</summary>
    public static readonly TimeSpan MissedRecheckInterval = TimeSpan.FromHours(6);

    /// <summary>
    /// Records that a watch found no entry on a tracker (the mapping file and
    /// Shoko had none), so it can be tried again once the mapping file has
    /// one. Later misses of the same series are added, since its episodes may
    /// belong to different entries, and keep the first time it missed.
    /// </summary>
    public void RecordMissed(int userID, string tracker, int seriesID, int slot, int episodeID, DateTimeOffset eventAt, DateTimeOffset now)
    {
        lock (_lock)
        {
            var key = MissedKey(userID, tracker, seriesID, slot);
            var old = _state.Missed.GetValueOrDefault(key);
            var episodes = old?.Episodes() ?? [];
            episodes[episodeID] = eventAt;
            _state.Missed[key] = new MissedRecord
            {
                UserID = userID,
                Tracker = tracker,
                SeriesID = seriesID,
                Slot = slot,
                Since = old?.Since ?? now,
                LastChecked = now,
            }.With(episodes);
            _dirty = true;
        }
    }

    /// <summary>The episodes of a series that found no entry on a tracker, and when each was watched.</summary>
    public IReadOnlyDictionary<int, DateTimeOffset> MissedEpisodes(int userID, string tracker, int seriesID, int slot)
    {
        lock (_lock)
            return _state.Missed.GetValueOrDefault(MissedKey(userID, tracker, seriesID, slot))?.Episodes() ?? [];
    }

    /// <summary>Forgets a miss: the series found its entry, or will not be synced.</summary>
    /// <param name="userID">The Shoko user.</param>
    /// <param name="tracker">The tracker.</param>
    /// <param name="seriesID">The Shoko series.</param>
    /// <param name="slot">Regular episodes or specials.</param>
    /// <param name="except">The episodes that still have no entry and stay; <c>null</c> for none.</param>
    public void ClearMissed(int userID, string tracker, int seriesID, int slot, IReadOnlySet<int>? except = null)
    {
        lock (_lock)
        {
            var key = MissedKey(userID, tracker, seriesID, slot);
            if (!_state.Missed.TryGetValue(key, out var record))
                return;
            var episodes = record.Episodes();
            var left = episodes.Where(e => except?.Contains(e.Key) is true).ToDictionary();
            if (left.Count == episodes.Count)
                return;
            if (left.Count is 0)
                _state.Missed.Remove(key);
            else
                record.With(left);
            _dirty = true;
        }
    }

    /// <summary>
    /// The misses due for another try (last tried at least
    /// <see cref="MissedRecheckInterval"/> ago), marked as tried now; misses
    /// older than <see cref="MissedLifetime"/> are given up.
    /// </summary>
    public IReadOnlyList<MissedRecord> TakeDueMissed(DateTimeOffset now)
    {
        lock (_lock)
        {
            var due = new List<MissedRecord>();
            foreach (var (key, record) in _state.Missed.ToList())
            {
                if (now - record.Since >= MissedLifetime)
                {
                    _state.Missed.Remove(key);
                    _dirty = true;
                }
                else if (now - record.LastChecked >= MissedRecheckInterval)
                {
                    record.LastChecked = now;
                    due.Add(record);
                    _dirty = true;
                }
            }

            return due;
        }
    }

    /// <summary>The misses being tried again, for the tests and the logs.</summary>
    public int MissedCount
    {
        get
        {
            lock (_lock)
                return _state.Missed.Count;
        }
    }

    private static string MissedKey(int userID, string tracker, int seriesID, int slot) => $"{userID}:{tracker}:{seriesID}:{slot}";

    // ---- File -------------------------------------------------------------

    /// <summary>
    /// Writes the state when it changed since the last write.
    /// </summary>
    public void Flush()
    {
        string json;
        lock (_lock)
        {
            if (!_dirty)
                return;
            _dirty = false;
            if (_file is null)
                return;
            if (_unread && !SetAside())
            {
                _dirty = true;
                return;
            }

            _unread = false;
            json = JsonSerializer.Serialize(_state, JsonOptions);
        }

        try
        {
            AtomicFile.WriteAllText(_file, json);
        }
        catch (Exception ex)
        {
            lock (_lock)
                _dirty = true;
            _logger.LogWarning(ex, "Unable to save the Tracker Sync state to {File}.", _file);
        }
    }

    private StateFile Read()
    {
        if (_file is null || !File.Exists(_file))
            return new StateFile();
        try
        {
            var state = JsonSerializer.Deserialize<StateFile>(ReadText(_file), JsonOptions) ?? new StateFile();
            state.Plays ??= [];
            state.Jobs ??= [];
            state.Undone ??= [];
            state.Sent ??= [];
            state.Missed ??= [];
            state.Rewatches ??= [];
            return state;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to read the Tracker Sync state from {File}; starting empty.", _file);
            _unread = !SetAside();
            if (_unread)
                _logger.LogWarning("{File} could not be moved aside either; it is left as it is, and the Tracker Sync state is kept in memory only until it can be.", _file);
            return new StateFile();
        }
    }

    // A file held by something else for a moment (a backup) is tried again.
    private string ReadText(string file)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(file);
            }
            catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException)
            {
                _wait(TimeSpan.FromSeconds(1));
            }
        }
    }

    /// <summary>Keeps the unreadable file under another name, so a new one can be written.</summary>
    private bool SetAside()
    {
        var aside = $"{_file}.unreadable-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        try
        {
            if (File.Exists(_file))
            {
                File.Move(_file, aside);
                _logger.LogWarning("The unreadable Tracker Sync state was kept as {File}.", aside);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to move {File} aside.", _file);
            return false;
        }
    }

    /// <summary>The file's shape.</summary>
    internal sealed class StateFile
    {
        public int Version { get; set; } = 1;

        public Dictionary<string, PlayRecord> Plays { get; set; } = [];

        public List<SavedJob> Jobs { get; set; } = [];

        public Dictionary<string, UndoRecord> Undone { get; set; } = [];

        public Dictionary<string, SentRecord> Sent { get; set; } = [];

        public Dictionary<string, MissedRecord> Missed { get; set; } = [];

        public Dictionary<string, RewatchRecord> Rewatches { get; set; } = [];
    }

    /// <summary>The last rewatch counted on one tracker entry of a user.</summary>
    internal sealed class RewatchRecord
    {
        public DateTimeOffset WatchedAt { get; set; }

        public int Count { get; set; }
    }

    /// <summary>A watch that found no entry on a tracker, tried again until it does.</summary>
    public sealed class MissedRecord
    {
        /// <summary>The Shoko user.</summary>
        public int UserID { get; set; }

        /// <summary>The tracker (<see cref="TrackerIDs"/>).</summary>
        public string Tracker { get; set; } = string.Empty;

        /// <summary>The Shoko series.</summary>
        public int SeriesID { get; set; }

        /// <summary>The queue key's third part: 0 for regular episodes, -1 for specials.</summary>
        public int Slot { get; set; }

        /// <summary>The episode whose watch missed (the latest one).</summary>
        public int EpisodeID { get; set; }

        /// <summary>When that watch happened, so a retry keeps the time.</summary>
        public DateTimeOffset EventAt { get; set; }

        /// <summary>The other episodes that missed, and when each was watched; <c>null</c> for none.</summary>
        public Dictionary<int, DateTimeOffset>? Earlier { get; set; }

        /// <summary>When the series first missed.</summary>
        public DateTimeOffset Since { get; set; }

        /// <summary>When it was last tried.</summary>
        public DateTimeOffset LastChecked { get; set; }

        /// <summary>Every episode that missed, and when each was watched.</summary>
        internal Dictionary<int, DateTimeOffset> Episodes() => new(Earlier ?? []) { [EpisodeID] = EventAt };

        internal MissedRecord With(Dictionary<int, DateTimeOffset> episodes)
        {
            var latest = episodes.OrderBy(e => e.Value).ThenBy(e => e.Key).Last();
            (EpisodeID, EventAt) = (latest.Key, latest.Value);
            Earlier = episodes.Count > 1 ? episodes.Where(e => e.Key != latest.Key).ToDictionary() : null;
            return this;
        }
    }

    /// <summary>The furthest the plugin sent to one tracker entry of a user.</summary>
    internal sealed class SentRecord
    {
        public ListStatus? Status { get; set; }

        public int Progress { get; set; }

        public DateTimeOffset At { get; set; }
    }

    /// <summary>What the plugin last saw of an episode for a user.</summary>
    internal sealed class PlayRecord
    {
        public bool Watched { get; set; }

        public int PlaybackCount { get; set; }
    }

    /// <summary>An undo that sticks while Shoko's watched state stays the same.</summary>
    internal sealed class UndoRecord
    {
        public int Progress { get; set; }

        public string WatchedState { get; set; } = string.Empty;

        public DateTimeOffset At { get; set; }
    }
}

/// <summary>
/// A queued job as saved to disk.
/// </summary>
public sealed class SavedJob
{
    /// <summary>The Shoko user.</summary>
    public int UserID { get; set; }

    /// <summary>The Shoko series.</summary>
    public int SeriesID { get; set; }

    /// <summary>The Shoko episode (the trigger, or the unwatched one).</summary>
    public int EpisodeID { get; set; }

    /// <summary>The queue key's third part.</summary>
    public int Slot { get; set; }

    /// <summary>When it is due.</summary>
    public DateTimeOffset Due { get; set; }

    /// <summary>Which attempt it is.</summary>
    public int Attempt { get; set; }

    /// <summary>The trackers still to sync; <c>null</c> for all.</summary>
    public List<string>? Trackers { get; set; }

    /// <summary>When the (latest) event came.</summary>
    public DateTimeOffset EventAt { get; set; }

    /// <summary>Whether it is an undo.</summary>
    public bool Undo { get; set; }

    /// <summary>The Shoko episodes whose save in this job was a rewatch.</summary>
    public List<int>? Repeats { get; set; }

    /// <summary>Whether it is another try of a watch that found no entry.</summary>
    public bool Recheck { get; set; }

    /// <summary>The other episodes waiting with <see cref="EpisodeID"/>; <c>null</c> for none.</summary>
    public List<SavedEpisode>? Earlier { get; set; }

    /// <summary>Whether something of it still has to go to a tracker.</summary>
    public bool IsFor(string tracker) => Trackers is null || Trackers.Contains(tracker) || Earlier?.Any(e => e.Trackers is null || e.Trackers.Contains(tracker)) is true;
}

/// <summary>
/// An episode waiting in a <see cref="SavedJob"/> beside its latest one.
/// </summary>
public sealed class SavedEpisode
{
    /// <summary>The Shoko episode.</summary>
    public int EpisodeID { get; set; }

    /// <summary>When it was watched.</summary>
    public DateTimeOffset EventAt { get; set; }

    /// <summary>The trackers still to sync; <c>null</c> for all.</summary>
    public List<string>? Trackers { get; set; }
}

/// <summary>
/// Writes a file through a temporary file in the same folder that then
/// replaces it, so readers see the old or the new content, never half.
/// </summary>
public static class AtomicFile
{
    /// <summary>
    /// Writes text to a file atomically.
    /// </summary>
    public static void WriteAllText(string path, string content)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (IOException)
            {
            }
        }
    }
}
