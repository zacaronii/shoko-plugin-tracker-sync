// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Shoko.Plugin.AnilistSync;

/// <summary>
/// Where a run of AniDB regular episodes sits on one tracker entry: AniDB
/// episodes <see cref="SourceStart"/> to <see cref="SourceEnd"/> are AniList
/// episodes <see cref="TargetStart"/> onwards, one to one.
/// </summary>
/// <param name="MediaID">The tracker's media ID (AniList's, so far).</param>
/// <param name="SourceStart">The first AniDB episode number of the run.</param>
/// <param name="SourceEnd">The last AniDB episode number of the run, or <c>null</c> when the run is open-ended.</param>
/// <param name="TargetStart">The AniList episode number of <see cref="SourceStart"/>.</param>
public sealed record MappingTarget(int MediaID, int SourceStart, int? SourceEnd, int TargetStart)
{
    /// <summary>
    /// A whole AniDB anime as a whole tracker entry, episode for episode.
    /// </summary>
    public static MappingTarget Identity(int anilistID) => new(anilistID, 1, null, 1);

    /// <summary>
    /// Whether the AniDB episode number falls in this run.
    /// </summary>
    public bool Contains(int anidbEpisodeNumber)
        => anidbEpisodeNumber >= SourceStart && (SourceEnd is null || anidbEpisodeNumber <= SourceEnd);
}

/// <summary>
/// The AniDB to tracker part of an anibridge-mappings file (schema v3):
/// <c>"anidb:{id}:R"</c> keys, the regular episodes, and their
/// <c>"{provider}:{id}"</c> targets (<c>anilist</c> by default; <c>mal</c> has the same shape). Specials and other scopes are left out.
/// </summary>
/// <remarks>
/// A target range with commas (non-contiguous) or a ratio (<c>|n</c>) is not
/// one to one and is skipped, as is anything that does not parse; those are a
/// handful of entries in the whole file.
/// </remarks>
public sealed class AnimeMappings
{
    private readonly Dictionary<int, IReadOnlyList<MappingTarget>> _byAnidbID;

    /// <summary>
    /// Mappings with no entries.
    /// </summary>
    public static AnimeMappings Empty { get; } = new([]);

    private AnimeMappings(Dictionary<int, IReadOnlyList<MappingTarget>> byAnidbID)
        => _byAnidbID = byAnidbID;

    /// <summary>
    /// How many AniDB anime have at least one target.
    /// </summary>
    public int Count => _byAnidbID.Count;

    /// <summary>
    /// The targets of an AniDB anime's regular episodes, ordered by
    /// their first AniDB episode; empty when there are none.
    /// </summary>
    public IReadOnlyList<MappingTarget> Get(int anidbAnimeID)
        => _byAnidbID.TryGetValue(anidbAnimeID, out var targets) ? targets : [];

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

        var result = new Dictionary<int, IReadOnlyList<MappingTarget>>();
        foreach (var entry in root.EnumerateObject())
        {
            if (!TryParseAnidbRegularKey(entry.Name, out var anidbID) || entry.Value.ValueKind is not JsonValueKind.Object)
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
                    if (TryParseRange(range.Name, range.Value.GetString()!, out var sourceStart, out var sourceEnd, out var targetStart))
                        targets.Add(new(mediaID, sourceStart, sourceEnd, targetStart));
                }
            }

            if (targets.Count > 0)
                result[anidbID] = [.. targets.OrderBy(t => t.SourceStart).ThenBy(t => t.MediaID)];
        }

        return new(result);
    }

    private static bool TryParseAnidbRegularKey(string key, out int anidbID)
    {
        anidbID = 0;
        var parts = key.Split(':');
        return parts.Length is 3 && parts[0] is "anidb" && parts[2] is "R" && TryParsePositive(parts[1], out anidbID);
    }

    private static bool TryParseTargetKey(string key, string provider, out int mediaID)
    {
        mediaID = 0;
        var parts = key.Split(':');
        return parts.Length is 2 && parts[0] == provider && TryParsePositive(parts[1], out mediaID);
    }

    /// <summary>
    /// Parses one source range and its target range: <c>"x"</c>,
    /// <c>"x-y"</c> or <c>"x-"</c> on each side.
    /// </summary>
    internal static bool TryParseRange(string source, string target, out int sourceStart, out int? sourceEnd, out int targetStart)
    {
        sourceEnd = null;
        targetStart = 0;
        if (!TryParseSimpleRange(source, out sourceStart, out sourceEnd, out var sourceOpen))
            return false;
        if (target.Contains(',') || target.Contains('|'))
            return false;
        if (!TryParseSimpleRange(target, out targetStart, out var targetEnd, out var targetOpen))
            return false;

        // A one-to-one run has as many episodes on each side.
        if (sourceOpen != targetOpen)
            return false;
        if (sourceEnd is { } se && targetEnd is { } te && se - sourceStart != te - targetStart)
            return false;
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
