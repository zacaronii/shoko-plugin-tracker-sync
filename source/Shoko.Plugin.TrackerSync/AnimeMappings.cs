// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// Which AniDB episodes a mapping is about: the regular episodes
/// (<c>anidb:{id}:R</c>) or the specials (<c>anidb:{id}:S</c>).
/// </summary>
public enum EpisodeScope
{
    /// <summary>Regular episodes (AniDB type Episode).</summary>
    Regular,
    /// <summary>Specials (AniDB type Special).</summary>
    Special,
}

/// <summary>
/// One part of a target range: episodes <see cref="Start"/> to
/// <see cref="End"/> (<c>null</c>: open-ended).
/// </summary>
public sealed record TargetSegment(int Start, int? End)
{
    /// <summary>The number of episodes; <c>null</c> when open-ended.</summary>
    public int? Count => End is { } end ? end - Start + 1 : null;
}

/// <summary>
/// Where a run of AniDB episodes sits on one tracker entry: AniDB episodes
/// <see cref="SourceStart"/> to <see cref="SourceEnd"/> are the tracker's
/// episodes from <see cref="TargetStart"/> on, one to one unless
/// <see cref="Ratio"/> says otherwise, and in order through
/// <see cref="Segments"/> when the target range has gaps.
/// </summary>
/// <param name="MediaID">The tracker's media ID.</param>
/// <param name="SourceStart">The first AniDB episode number of the run.</param>
/// <param name="SourceEnd">The last AniDB episode number of the run, or <c>null</c> when the run is open-ended.</param>
/// <param name="TargetStart">The tracker's episode number of <see cref="SourceStart"/>.</param>
public sealed record MappingTarget(int MediaID, int SourceStart, int? SourceEnd, int TargetStart)
{
    /// <summary>
    /// The target range's parts, when it has gaps (<c>"1-6,8-13"</c>);
    /// <c>null</c> for one contiguous run from <see cref="TargetStart"/>.
    /// </summary>
    public IReadOnlyList<TargetSegment>? Segments { get; init; }

    /// <summary>
    /// The anibridge ratio: <c>n &gt; 1</c>, one source episode is
    /// <c>n</c> target episodes; <c>n &lt; -1</c>, <c>|n|</c> source
    /// episodes are one target episode; <c>1</c>, one to one.
    /// </summary>
    public int Ratio { get; init; } = 1;

    /// <summary>The AniDB episodes this maps: regular episodes or specials.</summary>
    public EpisodeScope Scope { get; init; } = EpisodeScope.Regular;

    /// <summary>
    /// A whole AniDB anime as a whole tracker entry, episode for episode.
    /// </summary>
    public static MappingTarget Identity(int anilistID) => new(anilistID, 1, null, 1);

    /// <summary>
    /// Whether the AniDB episode number falls in this run.
    /// </summary>
    public bool Contains(int anidbEpisodeNumber)
        => anidbEpisodeNumber >= SourceStart && (SourceEnd is null || anidbEpisodeNumber <= SourceEnd);

    /// <summary>
    /// The tracker progress when the first <paramref name="runLength"/>
    /// source episodes of this run are watched: the number of the last
    /// target episode they fully cover; 0 when they cover none (a ratio
    /// below -1 needs several source episodes per target episode);
    /// <c>null</c> when the run goes past the target range.
    /// </summary>
    public int? ProgressThrough(int runLength)
    {
        if (runLength <= 0)
            return 0;
        long covered = Ratio < -1 ? runLength / -Ratio : (long)runLength * Math.Max(1, Ratio);
        if (covered is 0)
            return 0;
        return TargetNumberAt(covered - 1);
    }

    /// <summary>
    /// The tracker progress once every source episode of this run up to
    /// <paramref name="anidbEpisodeNumber"/> is watched; <c>null</c> when the
    /// episode is not in the run.
    /// </summary>
    public int? ProgressAt(int anidbEpisodeNumber)
        => Contains(anidbEpisodeNumber) ? ProgressThrough(anidbEpisodeNumber - SourceStart + 1) : null;

    // The target episode number of the n-th (0-based) target episode of the run.
    private int? TargetNumberAt(long index)
    {
        if (Segments is null)
            return index > int.MaxValue - TargetStart ? null : TargetStart + (int)index;
        foreach (var segment in Segments)
        {
            if (segment.Count is not { } count || index < count)
                return segment.Start + (int)index;
            index -= count;
        }

        return null;
    }

    /// <inheritdoc/>
    public bool Equals(MappingTarget? other)
        => other is not null && MediaID == other.MediaID && SourceStart == other.SourceStart && SourceEnd == other.SourceEnd && TargetStart == other.TargetStart
            && Ratio == other.Ratio && Scope == other.Scope
            && (Segments ?? []).SequenceEqual(other.Segments ?? []);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(MediaID, SourceStart, SourceEnd, TargetStart, Ratio, Scope, Segments?.Count ?? 0);
}

/// <summary>
/// The AniDB to tracker part of an anibridge-mappings file (schema v3):
/// <c>"anidb:{id}:R"</c> (regular episodes) and <c>"anidb:{id}:S"</c>
/// (specials) keys, and their <c>"{provider}:{id}"</c> targets
/// (<c>anilist</c> by default; <c>mal</c> has the same shape).
/// </summary>
/// <remarks>
/// <para>A source range is <c>x</c>, <c>x-y</c> or <c>x-</c>. A target range
/// is one or more such parts separated by commas (episodes in the gaps are
/// skipped), with an optional <c>|ratio</c> at the end: <c>|n</c>, one source
/// episode is <c>n</c> target episodes; <c>|-n</c>, <c>n</c> source episodes
/// are one target episode.</para>
/// <para>A range whose two sides do not hold the same number of episodes
/// (after the ratio), or that does not parse, is skipped rather than
/// guessed at. Other scopes (credits, trailers, ...) are left out.</para>
/// </remarks>
public sealed class AnimeMappings
{
    private readonly Dictionary<(int, EpisodeScope), IReadOnlyList<MappingTarget>> _byAnidbID;

    /// <summary>
    /// Mappings with no entries.
    /// </summary>
    public static AnimeMappings Empty { get; } = new([]);

    private AnimeMappings(Dictionary<(int, EpisodeScope), IReadOnlyList<MappingTarget>> byAnidbID)
        => _byAnidbID = byAnidbID;

    /// <summary>
    /// How many AniDB anime have at least one target.
    /// </summary>
    public int Count => _byAnidbID.Keys.Select(k => k.Item1).Distinct().Count();

    /// <summary>
    /// The targets of an AniDB anime's regular episodes (or specials),
    /// ordered by their first AniDB episode; empty when there are none.
    /// </summary>
    public IReadOnlyList<MappingTarget> Get(int anidbAnimeID, EpisodeScope scope = EpisodeScope.Regular)
        => _byAnidbID.TryGetValue((anidbAnimeID, scope), out var targets) ? targets : [];

    /// <summary>
    /// Reads a mapping file.
    /// </summary>
    /// <exception cref="JsonException">The file is not a JSON object.</exception>
    /// <param name="json">The file.</param>
    /// <param name="provider">The target provider's key prefix.</param>
    public static AnimeMappings Parse(Stream json, string provider = "anilist")
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
        return Parse(document.RootElement, provider);
    }

    /// <summary>
    /// Reads a mapping file held in a string.
    /// </summary>
    public static AnimeMappings Parse(string json, string provider = "anilist")
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
        return Parse(document.RootElement, provider);
    }

    private static AnimeMappings Parse(JsonElement root, string provider)
    {
        if (root.ValueKind is not JsonValueKind.Object)
            throw new JsonException("A mapping file is a JSON object.");

        var result = new Dictionary<(int, EpisodeScope), IReadOnlyList<MappingTarget>>();
        foreach (var entry in root.EnumerateObject())
        {
            if (!TryParseAnidbKey(entry.Name, out var anidbID, out var scope) || entry.Value.ValueKind is not JsonValueKind.Object)
                continue;

            var targets = new List<MappingTarget>();
            foreach (var target in entry.Value.EnumerateObject())
            {
                if (!TryParseTargetKey(target.Name, provider, out var mediaID) || target.Value.ValueKind is not JsonValueKind.Object)
                    continue;

                foreach (var range in target.Value.EnumerateObject())
                {
                    if (range.Value.ValueKind is not JsonValueKind.String)
                        continue;
                    if (TryParseRange(mediaID, range.Name, range.Value.GetString()!, scope, out var parsed))
                        targets.Add(parsed);
                }
            }

            if (targets.Count > 0)
                result[(anidbID, scope)] = [.. targets.OrderBy(t => t.SourceStart).ThenBy(t => t.MediaID)];
        }

        return new(result);
    }

    private static bool TryParseAnidbKey(string key, out int anidbID, out EpisodeScope scope)
    {
        anidbID = 0;
        scope = EpisodeScope.Regular;
        var parts = key.Split(':');
        if (parts.Length is not 3 || parts[0] is not "anidb" || !TryParsePositive(parts[1], out anidbID))
            return false;
        switch (parts[2])
        {
            case "R":
                return true;
            case "S":
                scope = EpisodeScope.Special;
                return true;
            default:
                return false;
        }
    }

    private static bool TryParseTargetKey(string key, string provider, out int mediaID)
    {
        mediaID = 0;
        var parts = key.Split(':');
        return parts.Length is 2 && parts[0] == provider && TryParsePositive(parts[1], out mediaID);
    }

    /// <summary>
    /// Parses one source range and its target range: <c>"x"</c>,
    /// <c>"x-y"</c> or <c>"x-"</c> on the source side; one or more of those,
    /// comma separated, with an optional <c>|ratio</c>, on the target side.
    /// </summary>
    internal static bool TryParseRange(int mediaID, string source, string target, EpisodeScope scope, out MappingTarget result)
    {
        result = null!;
        if (!TryParseSimpleRange(source, out var sourceStart, out var sourceEnd, out var sourceOpen))
            return false;

        var ratio = 1;
        var bar = target.IndexOf('|');
        if (bar >= 0)
        {
            if (!int.TryParse(target[(bar + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ratio) || ratio is 0)
                return false;
            if (ratio is -1)
                ratio = 1;
            target = target[..bar];
        }

        var segments = new List<TargetSegment>();
        foreach (var part in target.Split(','))
        {
            if (!TryParseSimpleRange(part, out var start, out var end, out var open))
                return false;
            // Only the last part may be open, and the parts go up without overlapping.
            if (segments.Count > 0 && (segments[^1].End is not { } previous || start <= previous))
                return false;
            segments.Add(new TargetSegment(start, open ? null : end));
        }

        // Both sides hold the same number of episodes, after the ratio.
        var targetOpen = segments[^1].End is null;
        if (sourceOpen != targetOpen)
            return false;
        if (!sourceOpen)
        {
            long sourceCount = sourceEnd!.Value - sourceStart + 1;
            long targetCount = segments.Sum(s => (long)s.Count!.Value);
            var matches = ratio > 0 ? targetCount == sourceCount * ratio : sourceCount == targetCount * -ratio;
            if (!matches)
                return false;
        }

        result = new MappingTarget(mediaID, sourceStart, sourceOpen ? null : sourceEnd, segments[0].Start)
        {
            Segments = segments.Count > 1 ? segments : null,
            Ratio = ratio,
            Scope = scope,
        };
        return true;
    }

    private static bool TryParseSimpleRange(string text, out int start, out int? end, out bool open)
    {
        end = null;
        open = false;
        var dash = text.IndexOf('-');
        if (dash < 0)
        {
            if (!TryParsePositive(text, out start))
                return false;
            end = start;
            return true;
        }

        if (!TryParsePositive(text[..dash], out start))
            return false;
        var rest = text[(dash + 1)..];
        if (rest.Length is 0)
        {
            open = true;
            return true;
        }

        if (!TryParsePositive(rest, out var last) || last < start)
            return false;
        end = last;
        return true;
    }

    private static bool TryParsePositive(string text, out int value)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
}
