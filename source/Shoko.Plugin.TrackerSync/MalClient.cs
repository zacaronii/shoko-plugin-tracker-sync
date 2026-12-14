// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// Talks to MyAnimeList's API v2, one request at a time through its own
/// <see cref="RequestGate"/> (MAL does not document its limits, so about one
/// request a second). MAL's list terms are mapped onto <see cref="ListStatus"/>:
/// a completed entry with <c>is_rewatching</c> is <see cref="ListStatus.Repeating"/>.
/// It also does MAL's OAuth: authorization code with PKCE (<c>plain</c> only)
/// and refresh tokens.
/// </summary>
public sealed class MalClient : ITrackerService, ITrackerOAuth
{
    /// <inheritdoc cref="ITrackerService.Name"/>
    public string Name => "MyAnimeList";

    /// <inheritdoc cref="ITrackerService.ID"/>
    public string ID => TrackerIDs.MyAnimeList;

    /// <inheritdoc/>
    public bool UsesPkce => true;

    /// <summary>The API's base address.</summary>
    public const string ApiUrl = "https://api.myanimelist.net/v2";

    /// <summary>The authorize page.</summary>
    public const string AuthorizeUrl = "https://myanimelist.net/v1/oauth2/authorize";

    /// <summary>The token endpoint.</summary>
    public const string TokenUrl = "https://myanimelist.net/v1/oauth2/token";

    /// <summary>The name of the <see cref="HttpClient"/> used.</summary>
    public const string HttpClientName = "tracker-sync-mal";

    internal const string MediaFields = "id,num_episodes,status,my_list_status{status,num_episodes_watched,is_rewatching,num_times_rewatched,start_date,finish_date,score,tags,comments,updated_at}";

    private readonly Func<HttpClient> _http;

    private readonly RequestGate _gate;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="http">Gives the HTTP client to send with.</param>
    /// <param name="gate">MAL's rate limit, shared by all users.</param>
    /// <param name="delay">Waits between attempts.</param>
    /// <param name="time">The clock, for token expiry.</param>
    public MalClient(Func<HttpClient> http, RequestGate gate, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeProvider? time = null)
    {
        _http = http;
        _gate = gate;
        _delay = delay ?? Task.Delay;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    public async Task<TrackerMedia?> GetMediaAsync(string token, int mediaID, CancellationToken cancellationToken)
    {
        // nsfw=true so an adult entry is never taken for a missing one.
        var url = $"{ApiUrl}/anime/{mediaID}?fields={Uri.EscapeDataString(MediaFields)}&nsfw=true";
        var json = await Send(token, HttpMethod.Get, url, null, notFoundIsNull: true, cancellationToken).ConfigureAwait(false);
        if (json is not JsonObject anime)
            return null;

        var episodes = Int(anime["num_episodes"]);
        TrackerEntry? entry = null;
        if (anime["my_list_status"] is JsonObject list)
        {
            // An entry with a status the plugin does not know is still an entry, with progress to keep.
            var status = ParseStatus(Str(list["status"]));
            if (status is ListStatus.Completed && Bool(list["is_rewatching"]))
                status = ListStatus.Repeating;
            entry = new TrackerEntry(
                status,
                Int(list["num_episodes_watched"]) ?? 0,
                Int(list["num_times_rewatched"]) ?? 0,
                ParseDate(Str(list["start_date"])),
                ParseDate(Str(list["finish_date"])))
            {
                HasUserMarks = Int(list["score"]) is > 0 || list["tags"] is JsonArray tags && tags.Any(t => !string.IsNullOrWhiteSpace(Str(t))) || !string.IsNullOrWhiteSpace(Str(list["comments"])),
                UpdatedAt = DateTimeOffset.TryParse(Str(list["updated_at"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var updated) ? updated : null,
            };
        }

        var airing = Str(anime["status"]) is "currently_airing" or "not_yet_aired";
        return new TrackerMedia(Int(anime["id"]) ?? mediaID, episodes is > 0 ? episodes : null, entry, airing);
    }

    internal const string ListFields = "list_status{status,num_episodes_watched,is_rewatching,num_times_rewatched,start_date,finish_date},num_episodes,status";

    /// <summary>The most pages of a list read (1000 each), as a guard against a list that never ends.</summary>
    internal const int MaxListPages = 40;

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<int, TrackerMedia>> GetListAsync(string token, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, TrackerMedia>();
        string? url = $"{ApiUrl}/users/@me/animelist?fields={Uri.EscapeDataString(ListFields)}&limit=1000&nsfw=true";
        for (var page = 0; url is not null && page < MaxListPages; page++)
        {
            var json = await Send(token, HttpMethod.Get, url, null, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
            foreach (var item in json?["data"] as JsonArray ?? [])
            {
                if (item?["node"] is not JsonObject anime || Int(anime["id"]) is not { } id)
                    continue;
                TrackerEntry? entry = null;
                if (item["list_status"] is JsonObject list)
                {
                    var status = ParseStatus(Str(list["status"]));
                    if (status is ListStatus.Completed && Bool(list["is_rewatching"]))
                        status = ListStatus.Repeating;
                    entry = new TrackerEntry(
                        status,
                        Int(list["num_episodes_watched"]) ?? 0,
                        Int(list["num_times_rewatched"]) ?? 0,
                        ParseDate(Str(list["start_date"])),
                        ParseDate(Str(list["finish_date"])));
                }

                var episodes = Int(anime["num_episodes"]);
                result[id] = new TrackerMedia(id, episodes is > 0 ? episodes : null, entry, Str(anime["status"]) is "currently_airing" or "not_yet_aired");
            }

            // Only ever follow a next page on MyAnimeList's own API, where the token may go.
            var next = Str(json?["paging"]?["next"]);
            url = next is not null && next.StartsWith(ApiUrl + "/", StringComparison.Ordinal) ? next : null;
        }

        return result;
    }

    /// <inheritdoc/>
    public async Task SaveEntryAsync(string token, EntryUpdate update, CancellationToken cancellationToken)
    {
        var form = BuildUpdateForm(update);
        await Send(token, HttpMethod.Patch, $"{ApiUrl}/anime/{update.MediaID}/my_list_status", form, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task DeleteEntryAsync(string token, TrackerMedia media, CancellationToken cancellationToken)
    {
        // A 404 means the anime is not on the list: already gone.
        await Send(token, HttpMethod.Delete, $"{ApiUrl}/anime/{media.ID}/my_list_status", null, notFoundIsNull: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The form fields of a list update: only the fields being set; never a
    /// score, tags, comments, priority or rewatch value. MyAnimeList has no
    /// private flag, so <see cref="EntryUpdate.Private"/> is not sent.
    /// </summary>
    internal static List<KeyValuePair<string, string>> BuildUpdateForm(EntryUpdate update)
    {
        var form = new List<KeyValuePair<string, string>>();
        void Add(string key, string value) => form.Add(new(key, value));
        switch (update.Status)
        {
            case ListStatus.Repeating:
                // MAL keeps a rewatch as a completed entry with the flag set.
                Add("status", "completed");
                Add("is_rewatching", "true");
                break;
            case ListStatus.Completed:
                Add("status", "completed");
                Add("is_rewatching", "false");
                break;
            case { } status:
                Add("status", StatusName(status));
                break;
        }

        if (update.Progress is { } progress)
            Add("num_watched_episodes", progress.ToString(CultureInfo.InvariantCulture));
        if (update.Repeat is { } repeat)
            Add("num_times_rewatched", repeat.ToString(CultureInfo.InvariantCulture));
        // An empty date clears it with an empty value: only the undo sends one.
        if (update.StartedAt is { } started)
            Add("start_date", DateText(started) ?? string.Empty);
        if (update.CompletedAt is { } completed)
            Add("finish_date", DateText(completed) ?? string.Empty);
        return form;
    }

    /// <inheritdoc/>
    public string BuildAuthorizeUrl(OAuthCredentials client, string redirectUri, string state, string? codeChallenge)
        => $"{AuthorizeUrl}?response_type=code&client_id={Uri.EscapeDataString(client.ClientID.Trim())}&state={Uri.EscapeDataString(state)}&redirect_uri={Uri.EscapeDataString(redirectUri)}&code_challenge={Uri.EscapeDataString(codeChallenge ?? throw new ArgumentNullException(nameof(codeChallenge)))}&code_challenge_method=plain";

    /// <inheritdoc/>
    public Task<TokenSet> ExchangeCodeAsync(OAuthCredentials client, string code, string redirectUri, string? codeVerifier, CancellationToken cancellationToken)
    {
        var fields = ClientFields(client);
        fields.Add(new("grant_type", "authorization_code"));
        fields.Add(new("code", code));
        fields.Add(new("code_verifier", codeVerifier ?? throw new ArgumentNullException(nameof(codeVerifier))));
        fields.Add(new("redirect_uri", redirectUri));
        return OAuthTokenEndpoint.PostAsync(_http(), _gate, TokenUrl, () => new FormUrlEncodedContent(fields), Name, isRefresh: false, _time, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<TokenSet> RefreshAsync(OAuthCredentials client, string refreshToken, CancellationToken cancellationToken)
    {
        var fields = ClientFields(client);
        fields.Add(new("grant_type", "refresh_token"));
        fields.Add(new("refresh_token", refreshToken));
        return OAuthTokenEndpoint.PostAsync(_http(), _gate, TokenUrl, () => new FormUrlEncodedContent(fields), Name, isRefresh: true, _time, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<string?> GetViewerNameAsync(string accessToken, CancellationToken cancellationToken)
    {
        var json = await Send(accessToken, HttpMethod.Get, $"{ApiUrl}/users/@me", null, notFoundIsNull: false, cancellationToken).ConfigureAwait(false);
        return Str(json?["name"]);
    }

    private static List<KeyValuePair<string, string>> ClientFields(OAuthCredentials client)
    {
        var fields = new List<KeyValuePair<string, string>> { new("client_id", client.ClientID.Trim()) };
        if (!string.IsNullOrWhiteSpace(client.ClientSecret))
            fields.Add(new("client_secret", client.ClientSecret.Trim()));
        return fields;
    }

    private async Task<JsonNode?> Send(string token, HttpMethod method, string url, List<KeyValuePair<string, string>>? form, bool notFoundIsNull, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            HttpResponseMessage response;
            try
            {
                using var request = new HttpRequestMessage(method, url);
                if (form is not null)
                    request.Content = new FormUrlEncodedContent(form);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _http().SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
            {
                if (attempt >= AnilistClient.MaxAttempts)
                    throw new TrackerException($"MyAnimeList could not be reached: {ex.Message}", isTransient: true) { TrackerDown = true };
                await _delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                var status = response.StatusCode;
                if (status is HttpStatusCode.TooManyRequests)
                {
                    // Retry-After as seconds or as an HTTP date.
                    _gate.PauseFor(RetryAfterHeader.Read(response, _time, AnilistClient.DefaultRetryAfter, AnilistClient.MaxRetryAfter));
                    if (attempt >= AnilistClient.MaxAttempts)
                        throw new TrackerException("MyAnimeList kept answering 429 Too Many Requests.", isTransient: true) { TrackerDown = true };
                    continue;
                }

                if ((int)status >= 500)
                {
                    if (attempt >= AnilistClient.MaxAttempts)
                        throw new TrackerException($"MyAnimeList answered HTTP {(int)status}.", isTransient: true) { TrackerDown = true };
                    await _delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (status is HttpStatusCode.Unauthorized)
                    throw new TrackerAuthException("MyAnimeList refused the access token.");
                if (status is HttpStatusCode.NotFound && notFoundIsNull)
                    return null;
                if (!response.IsSuccessStatusCode)
                    throw new TrackerException($"MyAnimeList answered HTTP {(int)status}.", isTransient: HttpFailure.MayPass((int)status));

                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                JsonNode? json;
                try
                {
                    json = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    throw new TrackerException($"MyAnimeList answered HTTP {(int)status} with a body that is not JSON.", isTransient: true);
                }

                // Only a 404 means "not there": an empty answer to a read says nothing.
                if (method == HttpMethod.Get && json is not JsonObject)
                    throw new TrackerException($"MyAnimeList answered HTTP {(int)status} without the data asked for.", isTransient: true);
                return json;
            }
        }
    }

    internal static string StatusName(ListStatus status) => status switch
    {
        ListStatus.Current => "watching",
        ListStatus.Completed or ListStatus.Repeating => "completed",
        ListStatus.Paused => "on_hold",
        ListStatus.Dropped => "dropped",
        ListStatus.Planning => "plan_to_watch",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    internal static ListStatus? ParseStatus(string? text) => text switch
    {
        "watching" => ListStatus.Current,
        "completed" => ListStatus.Completed,
        "on_hold" => ListStatus.Paused,
        "dropped" => ListStatus.Dropped,
        "plan_to_watch" => ListStatus.Planning,
        _ => null,
    };

    internal static FuzzyDate ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return FuzzyDate.None;
        var parts = text.Split('-');
        int? Part(int i) => parts.Length > i && int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
        return new FuzzyDate(Part(0), Part(1), Part(2));
    }

    private static string? DateText(FuzzyDate date)
        => date.Year is { } y
            ? date.Month is { } m
                ? date.Day is { } d ? $"{y:D4}-{m:D2}-{d:D2}" : $"{y:D4}-{m:D2}"
                : $"{y:D4}"
            : null;

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static bool Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
