// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Moq;
using Shoko.Abstractions.User;

namespace Shoko.Plugin.TrackerSync.Tests;

/// <summary>
/// A stand-in for MyAnimeList's API v2 and its token endpoint: keeps one list
/// per test, answers GET anime and applies PATCH my_list_status to it.
/// Records every request. Never touches the network.
/// </summary>
internal sealed class FakeMal : HttpMessageHandler
{
    public sealed class Anime
    {
        public int? Episodes { get; set; }
        public string? Status { get; set; }
        public int Watched { get; set; }
        public bool Rewatching { get; set; }
        public int Times { get; set; }
        public string? StartDate { get; set; }
        public string? FinishDate { get; set; }
        /// <summary>What only the user sets.</summary>
        public int Score { get; set; }
        public string Comments { get; set; } = "";
        /// <summary>MAL's updated_at, when <see cref="Now"/> is set; left out of the answer otherwise.</summary>
        public DateTimeOffset? UpdatedAt { get; set; }
        /// <summary>MAL's anime status: finished_airing, currently_airing, not_yet_aired.</summary>
        public string AiringStatus { get; set; } = "finished_airing";
    }

    public sealed record Request(HttpMethod Method, Uri Uri, Dictionary<string, string> Form, string? Bearer);

    public const string Token = "mal-access-token-1";

    public const string RefreshToken = "mal-refresh-token-1";

    public const string NewToken = "mal-access-token-2";

    public const string NewRefreshToken = "mal-refresh-token-2";

    public const string GoodCode = "mal-good-code";

    public string ValidToken { get; set; } = Token;

    public string ValidRefreshToken { get; set; } = RefreshToken;

    /// <summary>The verifier the code was issued for, as the authorize page got it (plain challenge).</summary>
    public string? ExpectedVerifier { get; set; }

    public Dictionary<int, Anime> Media { get; } = [];

    /// <summary>The site's clock: a save marks the entry changed then.</summary>
    public Func<DateTimeOffset>? Now { get; set; }

    public List<Request> Requests { get; } = [];

    public List<Request> Patches => [.. Requests.Where(r => r.Method == HttpMethod.Patch)];

    public List<Request> Deletes => [.. Requests.Where(r => r.Method == HttpMethod.Delete)];

    public List<Request> TokenRequests => [.. Requests.Where(r => r.Uri.AbsoluteUri == MalClient.TokenUrl)];

    public Queue<Func<HttpResponseMessage>> Interjections { get; } = new();

    public Queue<Func<HttpResponseMessage>> TokenInterjections { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>();
        if (request.Content is not null)
        {
            var text = await request.Content.ReadAsStringAsync(cancellationToken);
            foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                form[Uri.UnescapeDataString(parts[0].Replace('+', ' '))] = Uri.UnescapeDataString(parts.Length > 1 ? parts[1].Replace('+', ' ') : "");
            }
        }

        var record = new Request(request.Method, request.RequestUri!, form, request.Headers.Authorization?.Parameter);
        Requests.Add(record);

        if (request.RequestUri!.AbsoluteUri == MalClient.TokenUrl)
        {
            var answer = TokenInterjections.TryDequeue(out var t) ? t() : Tokens(form);
            // A request called off meanwhile loses its answer, as on a real connection.
            cancellationToken.ThrowIfCancellationRequested();
            return answer;
        }

        if (Interjections.TryDequeue(out var interjection))
            return interjection();
        if (request.Headers.Authorization is not { Scheme: "Bearer" } auth || auth.Parameter != ValidToken)
            return Json("""{"error":"invalid_token"}""", HttpStatusCode.Unauthorized);

        var path = request.RequestUri.AbsolutePath;
        if (path == "/v2/users/@me")
            return Json("""{"id":7,"name":"MalViewer"}""");

        if (path == "/v2/users/@me/animelist")
        {
            var data = new List<JsonObject>();
            foreach (var (mid, a) in Media.Where(m => m.Value.Status is not null))
            {
                var listStatus = new JsonObject { ["status"] = a.Status, ["score"] = a.Score, ["num_episodes_watched"] = a.Watched, ["is_rewatching"] = a.Rewatching, ["num_times_rewatched"] = a.Times };
                if (a.StartDate is not null)
                    listStatus["start_date"] = a.StartDate;
                if (a.FinishDate is not null)
                    listStatus["finish_date"] = a.FinishDate;
                data.Add(new JsonObject { ["node"] = new JsonObject { ["id"] = mid, ["title"] = "x", ["num_episodes"] = a.Episodes ?? 0, ["status"] = a.AiringStatus }, ["list_status"] = listStatus });
            }

            // One anime on the first page and the rest on a second, so paging is followed.
            var second = request.RequestUri.Query.Contains("offset=1");
            var page = new JsonArray([.. (second ? data.Skip(1) : data.Take(1)).Select(n => (JsonNode)n)]);
            var paging = !second && data.Count > 1 ? new JsonObject { ["next"] = MalClient.ApiUrl + "/users/@me/animelist?offset=1&limit=1000" } : new JsonObject();
            return Json(new JsonObject { ["data"] = page, ["paging"] = paging }.ToJsonString());
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var id = int.Parse(segments[2]);
        if (!Media.TryGetValue(id, out var anime))
            return Json("""{"error":"not_found"}""", HttpStatusCode.NotFound);

        if (request.Method == HttpMethod.Delete)
        {
            if (anime.Status is null)
                return Json("""{"error":"not_found"}""", HttpStatusCode.NotFound);
            (anime.Status, anime.Watched, anime.Rewatching, anime.Times, anime.StartDate, anime.FinishDate) = (null, 0, false, 0, null, null);
            return Json("[]");
        }

        if (request.Method == HttpMethod.Patch)
        {
            if (form.TryGetValue("status", out var status))
                anime.Status = status;
            if (form.TryGetValue("num_watched_episodes", out var watched))
                anime.Watched = int.Parse(watched);
            if (form.TryGetValue("is_rewatching", out var rewatching))
                anime.Rewatching = rewatching == "true";
            if (form.TryGetValue("num_times_rewatched", out var times))
                anime.Times = int.Parse(times);
            if (form.TryGetValue("start_date", out var start))
                anime.StartDate = start.Length is 0 ? null : start;
            if (form.TryGetValue("finish_date", out var finish))
                anime.FinishDate = finish.Length is 0 ? null : finish;
            anime.Status ??= "watching";
            anime.UpdatedAt = Now?.Invoke();
            return Json("{\"status\":\"" + anime.Status + "\"}");
        }

        var list = anime.Status is null
            ? ""
            : ",\"my_list_status\":{\"status\":\"" + anime.Status + "\",\"score\":" + anime.Score + ",\"tags\":[],\"comments\":\"" + anime.Comments + "\",\"num_episodes_watched\":" + anime.Watched + ",\"is_rewatching\":" + (anime.Rewatching ? "true" : "false") + ",\"num_times_rewatched\":" + anime.Times + (anime.StartDate is null ? "" : ",\"start_date\":\"" + anime.StartDate + "\"") + (anime.FinishDate is null ? "" : ",\"finish_date\":\"" + anime.FinishDate + "\"") + (anime.UpdatedAt is { } updated ? ",\"updated_at\":\"" + updated.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture) + "\"" : "") + "}";
        return Json("{\"id\":" + id + ",\"num_episodes\":" + (anime.Episodes ?? 0) + ",\"status\":\"" + anime.AiringStatus + "\"" + list + "}");
    }

    private HttpResponseMessage Tokens(Dictionary<string, string> form)
    {
        var grant = form.GetValueOrDefault("grant_type");
        if (grant == "authorization_code" && form.GetValueOrDefault("code") == GoodCode && ExpectedVerifier is not null && form.GetValueOrDefault("code_verifier") == ExpectedVerifier)
            return Json("{\"token_type\":\"Bearer\",\"expires_in\":2678400,\"access_token\":\"" + Token + "\",\"refresh_token\":\"" + RefreshToken + "\"}");
        if (grant == "refresh_token" && form.GetValueOrDefault("refresh_token") == ValidRefreshToken)
        {
            ValidToken = NewToken;
            ValidRefreshToken = NewRefreshToken;
            return Json("{\"token_type\":\"Bearer\",\"expires_in\":2678400,\"access_token\":\"" + NewToken + "\",\"refresh_token\":\"" + NewRefreshToken + "\"}");
        }

        return Json("""{"error":"invalid_grant","message":"refresh token expired or revoked"}""", HttpStatusCode.BadRequest);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>Mapping targets per provider.</summary>
internal sealed class ProviderMappings(Dictionary<string, Dictionary<int, IReadOnlyList<MappingTarget>>> data) : IMappingSource
{
    public Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, CancellationToken cancellationToken)
        => GetAsync(anidbAnimeID, TrackerIDs.Anilist, cancellationToken);

    public Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, string provider, CancellationToken cancellationToken)
        => Task.FromResult(data.GetValueOrDefault(provider)?.GetValueOrDefault(anidbAnimeID) ?? []);

    /// <summary>One provider's map, to change in a test (the mapping file gaining an entry).</summary>
    public Dictionary<int, IReadOnlyList<MappingTarget>> For(string provider) => data[provider];

    /// <summary>Specials come from the provider's key with ":S" added.</summary>
    public Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, string provider, EpisodeScope scope, CancellationToken cancellationToken)
        => GetAsync(anidbAnimeID, scope is EpisodeScope.Special ? provider + ":S" : provider, cancellationToken);
}

/// <summary>User settings kept in memory, by user ID.</summary>
internal sealed class MemoryStore : IUserSettingsStore
{
    public Dictionary<int, TrackerSyncUserConfiguration> Data { get; } = [];

    public int Saves { get; private set; }

    public TrackerSyncUserConfiguration Load(IUser user)
        => Data.TryGetValue(user.LocalID, out var c) ? Copy(c) : new TrackerSyncUserConfiguration();

    public void Update(IUser user, Action<TrackerSyncUserConfiguration> change)
    {
        var c = Load(user);
        change(c);
        Data[user.LocalID] = c;
        Saves++;
    }

    public TrackerSyncUserConfiguration Get(int id) => Data.TryGetValue(id, out var c) ? c : new();

    private static TrackerSyncUserConfiguration Copy(TrackerSyncUserConfiguration c)
        => (TrackerSyncUserConfiguration)typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(c, null)!;
}

internal static class MalMake
{
    public static (MalClient Client, FakeMal Fake) Client(TimeProvider? time = null)
    {
        var fake = new FakeMal();
        var http = new HttpClient(fake);
        var gate = new RequestGate(() => 60, TimeProvider.System, Make.NoDelay);
        return (new MalClient(() => http, gate, Make.NoDelay, time), fake);
    }

    public static IUser User(int id, string name)
    {
        var user = new Mock<IUser>();
        user.Setup(u => u.LocalID).Returns(id);
        user.Setup(u => u.Username).Returns(name);
        return user.Object;
    }

    public static TrackerSyncConfiguration Config() => new()
    {
        DebounceSeconds = 0,
        AnilistClientID = "4242",
        AnilistClientSecret = "anilist-client-secret",
        MalClientID = "mal-client-id",
        MalClientSecret = "mal-client-secret",
    };
}
