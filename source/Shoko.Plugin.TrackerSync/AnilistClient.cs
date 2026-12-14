// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// Talks to AniList's GraphQL API, one request at a time through the shared
/// <see cref="RequestGate"/>. A 429 waits out Retry-After and tries again; a
/// server error or network failure tries again after a short wait; a refused
/// token is not retried. It also does AniList's OAuth (authorization code
/// grant; AniList tokens last a year and cannot be refreshed).
/// </summary>
public sealed class AnilistClient : ITrackerService, ITrackerOAuth
{
    /// <inheritdoc cref="ITrackerService.Name"/>
    public string Name => "AniList";

    /// <inheritdoc cref="ITrackerService.ID"/>
    public string ID => TrackerIDs.Anilist;

    /// <inheritdoc/>
    public bool UsesPkce => false;

    /// <summary>The authorize page.</summary>
    public const string AuthorizeUrl = "https://anilist.co/api/v2/oauth/authorize";

    /// <summary>The token endpoint.</summary>
    public const string TokenUrl = "https://anilist.co/api/v2/oauth/token";

    internal const string ViewerQuery = "query { Viewer { id name } }";

    /// <summary>The GraphQL endpoint.</summary>
    public const string GraphQLUrl = "https://graphql.anilist.co";

    /// <summary>The name of the <see cref="HttpClient"/> used.</summary>
    public const string HttpClientName = "tracker-sync-anilist";

    internal const int MaxAttempts = 3;

    internal static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(60);

    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(2);

    internal const string MediaQuery = """
        query ($id: Int) {
          Media(id: $id, type: ANIME) {
            id
            episodes
            status
            mediaListEntry {
              id
              status
              progress
              repeat
              startedAt { year month day }
              completedAt { year month day }
              score
              notes
              updatedAt
            }
          }
        }
        """;

    private readonly Func<HttpClient> _http;

    private readonly RequestGate _gate;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="http">Gives the HTTP client to send with.</param>
    /// <param name="gate">The shared rate limit.</param>
    /// <param name="delay">Waits between attempts; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> unless a test swaps it.</param>
    /// <param name="time">The clock, for token expiry.</param>
    public AnilistClient(Func<HttpClient> http, RequestGate gate, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeProvider? time = null)
    {
        _http = http;
        _gate = gate;
        _delay = delay ?? Task.Delay;
        _time = time ?? TimeProvider.System;
    }

    private readonly TimeProvider _time;

    /// <inheritdoc/>
    public string BuildAuthorizeUrl(OAuthCredentials client, string redirectUri, string state, string? codeChallenge)
        => $"{AuthorizeUrl}?client_id={Uri.EscapeDataString(client.ClientID.Trim())}&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_type=code&state={Uri.EscapeDataString(state)}";

    /// <inheritdoc/>
    public Task<TokenSet> ExchangeCodeAsync(OAuthCredentials client, string code, string redirectUri, string? codeVerifier, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = client.ClientID.Trim(),
            ["client_secret"] = client.ClientSecret?.Trim() ?? string.Empty,
            ["redirect_uri"] = redirectUri,
            ["code"] = code,
        }.ToJsonString();
        return OAuthTokenEndpoint.PostAsync(_http(), _gate, TokenUrl, () => new StringContent(body, Encoding.UTF8, "application/json"), Name, isRefresh: false, _time, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<TokenSet> RefreshAsync(OAuthCredentials client, string refreshToken, CancellationToken cancellationToken)
        => throw new TrackerAuthException("AniList tokens cannot be refreshed; connect again.");

    /// <inheritdoc/>
    public async Task<string?> GetViewerNameAsync(string accessToken, CancellationToken cancellationToken)
    {
        var data = await Send(accessToken, ViewerQuery, new JsonObject(), notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
        return data?["Viewer"]?["name"]?.GetValue<string>();
    }

    /// <inheritdoc/>
    public async Task<TrackerMedia?> GetMediaAsync(string token, int mediaID, CancellationToken cancellationToken)
    {
        var data = await Send(token, MediaQuery, new JsonObject { ["id"] = mediaID }, notFoundIsNull: true, cancellationToken).ConfigureAwait(false);
        if (data?["Media"] is not JsonObject media)
            return null;

        var entry = media["mediaListEntry"] is JsonObject e
            ? new TrackerEntry(
                ParseStatus(e["status"]?.GetValue<string>()),
                e["progress"]?.GetValue<int?>() ?? 0,
                e["repeat"]?.GetValue<int?>() ?? 0,
                ParseDate(e["startedAt"]),
                ParseDate(e["completedAt"]),
                e["id"]?.GetValue<int?>())
            {
                HasUserMarks = e["score"] is JsonValue score && score.TryGetValue<double>(out var points) && points > 0
                    || e["notes"] is JsonValue notes && notes.TryGetValue<string>(out var note) && !string.IsNullOrWhiteSpace(note),
                UpdatedAt = e["updatedAt"] is JsonValue updated && updated.TryGetValue<long>(out var seconds) && seconds > 0 ? DateTimeOffset.UnixEpoch.AddSeconds(seconds) : null,
            }
            : null;
        var airing = media["status"]?.GetValue<string>() is "RELEASING" or "NOT_YET_RELEASED";
        return new TrackerMedia(media["id"]?.GetValue<int>() ?? mediaID, media["episodes"]?.GetValue<int?>(), entry, airing);
    }

    /// <inheritdoc/>
    public async Task SaveEntryAsync(string token, EntryUpdate update, CancellationToken cancellationToken)
    {
        var (query, variables) = BuildSaveMutation(update);
        await Send(token, query, variables, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
    }

    internal const string ListQuery = """
        query ($userId: Int, $chunk: Int) {
          MediaListCollection(userId: $userId, type: ANIME, chunk: $chunk, perChunk: 500) {
            hasNextChunk
            lists {
              entries {
                id
                status
                progress
                repeat
                startedAt { year month day }
                completedAt { year month day }
                media { id episodes status }
              }
            }
          }
        }
        """;

    internal const string MediaInfoQuery = """
        query ($ids: [Int]) {
          Page(page: 1, perPage: 50) {
            media(id_in: $ids, type: ANIME) { id episodes status }
          }
        }
        """;

    /// <summary>The most chunks of a list read, as a guard against a list that never ends.</summary>
    internal const int MaxListChunks = 40;

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<int, TrackerMedia>> GetListAsync(string token, CancellationToken cancellationToken)
    {
        var viewer = await Send(token, ViewerQuery, new JsonObject(), notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
        if (viewer?["Viewer"]?["id"]?.GetValue<int?>() is not { } userID)
            throw new TrackerException("AniList did not say whose token this is.", isTransient: false);

        var result = new Dictionary<int, TrackerMedia>();
        for (var chunk = 1; chunk <= MaxListChunks; chunk++)
        {
            var data = await Send(token, ListQuery, new JsonObject { ["userId"] = userID, ["chunk"] = chunk }, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
            var collection = data?["MediaListCollection"];
            foreach (var list in collection?["lists"] as JsonArray ?? [])
            {
                foreach (var e in list?["entries"] as JsonArray ?? [])
                {
                    // An entry on a custom list is listed again there; the first is enough.
                    if (e?["media"] is not JsonObject media || media["id"]?.GetValue<int?>() is not { } id || result.ContainsKey(id))
                        continue;
                    var entry = new TrackerEntry(
                        ParseStatus(e["status"]?.GetValue<string>()),
                        e["progress"]?.GetValue<int?>() ?? 0,
                        e["repeat"]?.GetValue<int?>() ?? 0,
                        ParseDate(e["startedAt"]),
                        ParseDate(e["completedAt"]),
                        e["id"]?.GetValue<int?>());
                    result[id] = new TrackerMedia(id, media["episodes"]?.GetValue<int?>(), entry, IsAiring(media));
                }
            }

            if (collection?["hasNextChunk"]?.GetValue<bool?>() is not true)
                break;
        }

        return result;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<int, TrackerMedia>> GetMediaInfoAsync(string token, IReadOnlyCollection<int> mediaIDs, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, TrackerMedia>();
        foreach (var batch in mediaIDs.Distinct().Chunk(50))
        {
            var ids = new JsonArray([.. batch.Select(id => (JsonNode)id)]);
            var data = await Send(token, MediaInfoQuery, new JsonObject { ["ids"] = ids }, notFoundIsNull: true, cancellationToken).ConfigureAwait(false);
            foreach (var media in data?["Page"]?["media"] as JsonArray ?? [])
            {
                if (media?["id"]?.GetValue<int?>() is { } id)
                    result[id] = new TrackerMedia(id, media["episodes"]?.GetValue<int?>(), null, IsAiring(media));
            }
        }

        return result;
    }

    private static bool IsAiring(JsonNode media) => media["status"]?.GetValue<string>() is "RELEASING" or "NOT_YET_RELEASED";

    internal const string DeleteMutation = "mutation ($id: Int) { DeleteMediaListEntry(id: $id) { deleted } }";

    /// <inheritdoc/>
    public async Task DeleteEntryAsync(string token, TrackerMedia media, CancellationToken cancellationToken)
    {
        if (media.Entry?.ID is not { } id)
            throw new TrackerException($"AniList gave no list entry ID for anime {media.ID}, so the entry cannot be deleted.", isTransient: false);
        await Send(token, DeleteMutation, new JsonObject { ["id"] = id }, notFoundIsNull: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the SaveMediaListEntry mutation with only the fields being set.
    /// </summary>
    internal static (string Query, JsonObject Variables) BuildSaveMutation(EntryUpdate update)
    {
        var declarations = new List<string> { "$mediaId: Int" };
        var arguments = new List<string> { "mediaId: $mediaId" };
        var variables = new JsonObject { ["mediaId"] = update.MediaID };
        if (update.Status is { } status)
        {
            declarations.Add("$status: MediaListStatus");
            arguments.Add("status: $status");
            variables["status"] = StatusName(status);
        }

        if (update.Progress is { } progress)
        {
            declarations.Add("$progress: Int");
            arguments.Add("progress: $progress");
            variables["progress"] = progress;
        }

        if (update.Repeat is { } repeat)
        {
            declarations.Add("$repeat: Int");
            arguments.Add("repeat: $repeat");
            variables["repeat"] = repeat;
        }

        if (update.Private is { } isPrivate)
        {
            declarations.Add("$private: Boolean");
            arguments.Add("private: $private");
            variables["private"] = isPrivate;
        }

        // An empty date clears it (all parts null): only the undo sends one.
        if (update.StartedAt is { } started)
        {
            declarations.Add("$startedAt: FuzzyDateInput");
            arguments.Add("startedAt: $startedAt");
            variables["startedAt"] = DateNode(started);
        }

        if (update.CompletedAt is { } completed)
        {
            declarations.Add("$completedAt: FuzzyDateInput");
            arguments.Add("completedAt: $completedAt");
            variables["completedAt"] = DateNode(completed);
        }

        var query = $"mutation ({string.Join(", ", declarations)}) {{ SaveMediaListEntry({string.Join(", ", arguments)}) {{ id status progress repeat }} }}";
        return (query, variables);
    }

    private async Task<JsonNode?> Send(string token, string query, JsonObject variables, bool notFoundIsNull, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString();
        for (var attempt = 1; ; attempt++)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            HttpResponseMessage response;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, GraphQLUrl)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _http().SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
            {
                if (attempt >= MaxAttempts)
                    throw new TrackerException($"AniList could not be reached: {ex.Message}", isTransient: true) { TrackerDown = true };
                await _delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                // No requests left this minute: hold every request back until AniList resets the count.
                if (RetryAfterHeader.ExhaustedFor(response, _time, MaxRetryAfter) is { } exhausted)
                    _gate.PauseFor(exhausted);

                var status = response.StatusCode;
                if (status is HttpStatusCode.TooManyRequests)
                {
                    // The gate holds this and every other request back until then.
                    _gate.PauseFor(RetryAfterHeader.Read(response, _time, DefaultRetryAfter, MaxRetryAfter));
                    if (attempt >= MaxAttempts)
                        throw new TrackerException("AniList kept answering 429 Too Many Requests.", isTransient: true) { TrackerDown = true };
                    continue;
                }

                if ((int)status >= 500)
                {
                    if (attempt >= MaxAttempts)
                        throw new TrackerException($"AniList answered HTTP {(int)status}.", isTransient: true) { TrackerDown = true };
                    await _delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                // Not AniList itself talking (a firewall's or a maintenance page): no reason to give up, or to clear a token.
                if (ParseObject(text) is not { } json)
                    throw new TrackerException($"AniList answered HTTP {(int)status} with a body that is not JSON.", isTransient: true);

                if (json["errors"] is JsonArray { Count: > 0 } errors)
                {
                    var statuses = errors.Select(e => (e as JsonObject)?["status"] is JsonValue v && v.TryGetValue<int>(out var code) ? code : 0).ToList();
                    var messages = string.Join("; ", errors.Select(e => (e as JsonObject)?["message"] is JsonValue v && v.TryGetValue<string>(out var message) ? message : null).Where(m => !string.IsNullOrEmpty(m)));
                    if (notFoundIsNull && statuses.Contains(404))
                        return null;
                    if (status is HttpStatusCode.Unauthorized || statuses.Contains(401) || messages.Contains("Invalid token", StringComparison.OrdinalIgnoreCase))
                        throw new TrackerAuthException("AniList refused the access token; it may have expired. Connect again.");
                    throw new TrackerException($"AniList answered with an error: {messages}", isTransient: HttpFailure.MayPass((int)status) || statuses.Any(HttpFailure.MayPass));
                }

                if (status is HttpStatusCode.Unauthorized)
                    throw new TrackerAuthException("AniList refused the access token; it may have expired. Connect again.");
                if (!response.IsSuccessStatusCode)
                    throw new TrackerException($"AniList answered HTTP {(int)status}.", isTransient: HttpFailure.MayPass((int)status));

                return json["data"] as JsonObject ?? throw new TrackerException("AniList answered without data.", isTransient: true);
            }
        }
    }

    private static JsonObject? ParseObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string StatusName(ListStatus status) => status.ToString().ToUpperInvariant();

    private static ListStatus? ParseStatus(string? text)
        => Enum.TryParse<ListStatus>(text, ignoreCase: true, out var status) ? status : null;

    private static FuzzyDate ParseDate(JsonNode? node)
        => node is JsonObject o
            ? new FuzzyDate(o["year"]?.GetValue<int?>(), o["month"]?.GetValue<int?>(), o["day"]?.GetValue<int?>())
            : FuzzyDate.None;

    private static JsonObject DateNode(FuzzyDate date)
        => new() { ["year"] = date.Year, ["month"] = date.Month, ["day"] = date.Day };
}

/// <summary>
/// Spaces a tracker's requests out to a number per minute, for all users
/// together, and holds every request back after a 429 or when the tracker
/// says the minute's requests are used up. Each tracker has one.
/// </summary>
public sealed class RequestGate
{
    private readonly Func<int> _requestsPerMinute;

    private readonly TimeProvider _time;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    // One request at a time through the slot reservation.
    private readonly SemaphoreSlim _turn = new(1, 1);

    // Guards _next, which PauseFor changes from any thread.
    private readonly Lock _lock = new();

    private DateTimeOffset _next = DateTimeOffset.MinValue;

    /// <summary>
    /// Creates the gate.
    /// </summary>
    /// <param name="requestsPerMinute">Reads the current limit.</param>
    /// <param name="time">The clock.</param>
    /// <param name="delay">Waits; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> unless a test swaps it.</param>
    public RequestGate(Func<int> requestsPerMinute, TimeProvider time, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _requestsPerMinute = requestsPerMinute;
        _time = time;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// Waits for the next free slot. A pause asked for while waiting is
    /// waited out too.
    /// </summary>
    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DateTimeOffset? waitedFor = null;
            while (true)
            {
                TimeSpan wait;
                lock (_lock)
                {
                    var now = _time.GetUtcNow();
                    wait = _next - now;
                    // Free now, or waited for the slot and no pause came in meanwhile.
                    if (wait <= TimeSpan.Zero || waitedFor is { } waited && _next <= waited)
                    {
                        var rpm = Math.Clamp(_requestsPerMinute(), 1, 90);
                        _next = (now > _next ? now : _next) + TimeSpan.FromSeconds(60.0 / rpm);
                        return;
                    }

                    waitedFor = _next;
                }

                await _delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Holds every request back for a while, after the tracker asked for it.
    /// Safe from any thread; the longest pause wins.
    /// </summary>
    public void PauseFor(TimeSpan wait)
    {
        lock (_lock)
        {
            var until = _time.GetUtcNow() + wait;
            if (until > _next)
                _next = until;
        }
    }
}

/// <summary>
/// Reads how long a tracker asked to wait.
/// </summary>
internal static class RetryAfterHeader
{
    /// <summary>
    /// The wait a 429 asks for: Retry-After as seconds or as an HTTP date,
    /// else <paramref name="fallback"/>; at least a second, at most
    /// <paramref name="max"/>.
    /// </summary>
    public static TimeSpan Read(HttpResponseMessage response, TimeProvider time, TimeSpan fallback, TimeSpan max)
    {
        var wait = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - time.GetUtcNow(),
            _ => response.Headers.TryGetValues("Retry-After", out var values) && int.TryParse(values.FirstOrDefault(), out var seconds)
                ? TimeSpan.FromSeconds(seconds)
                : fallback,
        };
        if (wait < TimeSpan.FromSeconds(1))
            wait = TimeSpan.FromSeconds(1);
        return wait > max ? max : wait;
    }

    /// <summary>
    /// AniList's X-RateLimit-Remaining: when it says none are left, the wait
    /// until X-RateLimit-Reset (a Unix time), else a minute; <c>null</c> when
    /// requests are left or the header is missing.
    /// </summary>
    public static TimeSpan? ExhaustedFor(HttpResponseMessage response, TimeProvider time, TimeSpan max)
    {
        if (!response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) || !int.TryParse(values.FirstOrDefault(), out var remaining) || remaining > 0)
            return null;
        var wait = TimeSpan.FromMinutes(1);
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var reset) && long.TryParse(reset.FirstOrDefault(), out var unix))
            wait = DateTimeOffset.FromUnixTimeSeconds(unix) - time.GetUtcNow();
        if (wait < TimeSpan.FromSeconds(1))
            wait = TimeSpan.FromSeconds(1);
        return wait > max ? max : wait;
    }
}
