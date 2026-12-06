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
/// so a crash mid-write never leaves a broken file. A missing or unreadable
/// file starts empty. Never throws.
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

    /// <summary>
    /// Opens the store.
    /// </summary>
    /// <param name="file">The file; <c>null</c> keeps everything in memory only.</param>
    /// <param name="logger">The logger.</param>
    public PluginStateStore(string? file, ILogger logger)
    {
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
            var state = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(_file), JsonOptions) ?? new StateFile();
            state.Plays ??= [];
            state.Jobs ??= [];
            state.Undone ??= [];
            state.Sent ??= [];
            return state;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to read the Tracker Sync state from {File}; starting empty.", _file);
            return new StateFile();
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
