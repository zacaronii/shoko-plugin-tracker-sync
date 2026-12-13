// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// No mapping file could be had at all (the first download failed and there
/// is no cached copy). Transient: the sync is tried again later.
/// </summary>
public sealed class MappingsUnavailableException(string message) : TrackerException(message, isTransient: true);

/// <summary>
/// Finds the AniList targets of an AniDB anime in the mapping file.
/// </summary>
public interface IMappingSource
{
    /// <summary>
    /// The AniList targets of an AniDB anime's regular episodes; empty when
    /// the anime is not mapped or no mapping file could be had.
    /// </summary>
    Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, CancellationToken cancellationToken);

    /// <summary>
    /// The targets on one tracker (<see cref="TrackerIDs"/>) of an AniDB
    /// anime's regular episodes; empty when there are none.
    /// </summary>
    Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, string provider, CancellationToken cancellationToken)
        => provider == TrackerIDs.Anilist ? GetAsync(anidbAnimeID, cancellationToken) : Task.FromResult<IReadOnlyList<MappingTarget>>([]);

    /// <summary>
    /// The targets on one tracker of an AniDB anime's regular episodes or
    /// specials; empty when there are none.
    /// </summary>
    Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, string provider, EpisodeScope scope, CancellationToken cancellationToken)
        => scope is EpisodeScope.Regular ? GetAsync(anidbAnimeID, provider, cancellationToken) : Task.FromResult<IReadOnlyList<MappingTarget>>([]);
}

/// <summary>
/// Keeps the mapping file in the plugin's cache folder, downloads it again
/// once it is older than the configured age (or damaged), and keeps the old copy when a
/// download fails. A lookup throws only <see cref="MappingsUnavailableException"/>,
/// when no mapping file could be had at all, so the sync is retried rather
/// than taken for an unmapped series.
/// </summary>
public sealed class MappingStore : IMappingSource
{
    /// <summary>
    /// The name of the <see cref="HttpClient"/> used for the download.
    /// </summary>
    public const string HttpClientName = "tracker-sync-mappings";

    private static readonly TimeSpan FailedDownloadBackoff = TimeSpan.FromMinutes(30);

    // With no mapping file at all, the next download is tried sooner.
    internal static readonly TimeSpan NothingLoadedBackoff = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a whole download may take. The client's own timeout stops at
    /// the headers, so without it a connection that dies while the file comes
    /// in would hold up every sync for good.
    /// </summary>
    internal TimeSpan DownloadLimit { get; init; } = TimeSpan.FromMinutes(5);

    private readonly IHttpClientFactory _httpClients;

    private readonly Func<TrackerSyncConfiguration> _config;

    private readonly string _cacheFile;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly SemaphoreSlim _lock = new(1, 1);

    private AnimeMappings? _mappings;

    private AnimeMappings _malMappings = AnimeMappings.Empty;

    private DateTimeOffset _nextCheck = DateTimeOffset.MinValue;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="httpClients">Makes the download client.</param>
    /// <param name="config">Reads the current plugin settings.</param>
    /// <param name="cacheFile">Where the downloaded file is kept.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public MappingStore(IHttpClientFactory httpClients, Func<TrackerSyncConfiguration> config, string cacheFile, TimeProvider time, ILogger logger)
    {
        _httpClients = httpClients;
        _config = config;
        _cacheFile = cacheFile;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, CancellationToken cancellationToken)
        => GetAsync(anidbAnimeID, TrackerIDs.Anilist, cancellationToken);

    /// <inheritdoc/>
    public Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, string provider, CancellationToken cancellationToken)
        => GetAsync(anidbAnimeID, provider, EpisodeScope.Regular, cancellationToken);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, string provider, EpisodeScope scope, CancellationToken cancellationToken)
    {
        AnimeMappings? mappings;
        try
        {
            mappings = await EnsureLoaded(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Unable to read the mappings.");
            mappings = _mappings;
        }

        if (mappings is null)
            throw new MappingsUnavailableException("The anibridge mappings are not loaded yet (the download failed and there is no cached copy).");
        return provider == TrackerIDs.MyAnimeList ? _malMappings.Get(anidbAnimeID, scope) : mappings.Get(anidbAnimeID, scope);
    }

    private async Task<AnimeMappings?> EnsureLoaded(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (now < _nextCheck)
            return _mappings;

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            if (now < _nextCheck)
                return _mappings;

            var config = _config();
            var maxAge = TimeSpan.FromHours(Math.Max(1, config.MappingsRefreshHours));
            var file = new FileInfo(_cacheFile);
            if (file.Exists && now - new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero) < maxAge && TryReadFile())
            {
                _nextCheck = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero) + maxAge;
                return _mappings;
            }

            if (await Download(config.MappingsUrl, cancellationToken).ConfigureAwait(false))
            {
                _mappings = ReadFile();
                _nextCheck = now + maxAge;
                _logger.LogInformation("Downloaded the mappings: {Count} AniDB anime mapped to AniList, {MalCount} to MyAnimeList.", _mappings.Count, _malMappings.Count);
                return _mappings;
            }

            // Keep what there is and try again later; sooner when there is nothing.
            if (file.Exists)
                TryReadFile();

            _nextCheck = now + (_mappings is null ? NothingLoadedBackoff : FailedDownloadBackoff);
            return _mappings;
        }
        finally
        {
            _lock.Release();
        }
    }

    // Loads the cached copy unless one is loaded already; a damaged copy is downloaded again, whatever its age.
    private bool TryReadFile()
    {
        if (_mappings is not null)
            return true;
        try
        {
            _mappings = ReadFile();
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The cached mappings file could not be read.");
            return false;
        }
    }

    // Reads both providers; the MAL half is kept beside the AniList half.
    private AnimeMappings ReadFile()
    {
        using (var mal = File.OpenRead(_cacheFile))
            _malMappings = AnimeMappings.Parse(mal, TrackerIDs.MyAnimeList);
        using var stream = File.OpenRead(_cacheFile);
        return AnimeMappings.Parse(stream);
    }

    private async Task<bool> Download(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            _logger.LogWarning("The mappings URL {Url} is not an http(s) address.", url);
            return false;
        }

        var temp = _cacheFile + ".download";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(DownloadLimit);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            using var client = _httpClients.CreateClient(HttpClientName);
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Downloading the AniList mappings failed: HTTP {Status}.", (int)response.StatusCode);
                return false;
            }

            await using (var target = File.Create(temp))
                await response.Content.CopyToAsync(target, limit.Token).ConfigureAwait(false);

            // Check it parses, and is a mapping file at all, before it replaces the cached copy.
            await using (var check = File.OpenRead(temp))
            {
                if (AnimeMappings.Parse(check).Count is 0)
                {
                    _logger.LogWarning("The downloaded mappings have no AniDB anime; they are not used.");
                    return false;
                }
            }

            File.Move(temp, _cacheFile, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Downloading the AniList mappings failed: not finished after {Limit:0} minutes.", DownloadLimit.TotalMinutes);
            return false;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Downloading the AniList mappings failed.");
            return false;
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
