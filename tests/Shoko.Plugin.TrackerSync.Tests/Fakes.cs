// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Shoko.Plugin.TrackerSync.Tests;

/// <summary>
/// A stand-in for AniList's GraphQL endpoint: keeps one list per test, answers
/// the Media query from it and applies SaveMediaListEntry to it. Records every
/// request. Never touches the network.
/// </summary>
internal sealed class FakeAnilist : HttpMessageHandler
{
    public sealed class Anime
    {
        public int? Episodes { get; set; }
        public string? Status { get; set; }
        public int Progress { get; set; }
        public int Repeat { get; set; }
        public bool HasEntry => Status is not null;
        public FuzzyDate StartedAt { get; set; } = FuzzyDate.None;
        public FuzzyDate CompletedAt { get; set; } = FuzzyDate.None;
        /// <summary>AniList's Media.status: FINISHED, RELEASING, ...</summary>
        public string MediaStatus { get; set; } = "FINISHED";
        public int EntryID { get; set; }
        /// <summary>What only the user sets.</summary>
        public double Score { get; set; }
        public string? Notes { get; set; }
        /// <summary>AniList's updatedAt, when <see cref="Now"/> is set; left out of the answer otherwise.</summary>
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    /// <summary>The site's clock: a save marks the entry changed then.</summary>
    public Func<DateTimeOffset>? Now { get; set; }

    /// <summary>How many saves go through but never get an answer.</summary>
    public int LostAnswers { get; set; }

    private int _nextEntryID = 9000;

    public const string Token = "test-token";

    public Dictionary<int, Anime> Media { get; } = [];

    public List<JsonObject> Requests { get; } = [];

    public List<JsonObject> Mutations => [.. Requests.Where(r => r["query"]!.GetValue<string>().TrimStart().StartsWith("mutation"))];

    /// <summary>Answers to send before the real ones, e.g. a 429.</summary>
    public Queue<Func<HttpResponseMessage>> Interjections { get; } = new();

    public const string GoodCode = "anilist-good-code";

    public const string ClientSecret = "anilist-client-secret";

    /// <summary>Requests to the OAuth token endpoint.</summary>
    public List<JsonObject> TokenRequests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
        if (request.RequestUri!.AbsoluteUri == AnilistClient.TokenUrl)
        {
            TokenRequests.Add(body);
            return body["grant_type"]?.GetValue<string>() == "authorization_code" && body["code"]?.GetValue<string>() == GoodCode && body["client_secret"]?.GetValue<string>() == ClientSecret
                ? Json("{\"token_type\":\"Bearer\",\"expires_in\":31536000,\"access_token\":\"" + Token + "\",\"refresh_token\":\"anilist-refresh\"}")
                : Json("""{"error":"invalid_request","message":"The authorization code is invalid"}""", HttpStatusCode.BadRequest);
        }

        Requests.Add(body);
        if (Interjections.TryDequeue(out var interjection))
            return interjection();

        if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: Token })
            return Json("""{"data":null,"errors":[{"message":"Invalid token","status":400}]}""", HttpStatusCode.BadRequest);

        var query = body["query"]!.GetValue<string>();
        var variables = body["variables"]!.AsObject();
        if (query.Contains("Viewer"))
            return Json("""{"data":{"Viewer":{"id":1,"name":"AniViewer"}}}""");
        if (query.Contains("MediaListCollection"))
        {
            var entries = new JsonArray();
            foreach (var (id, m) in Media.Where(m => m.Value.HasEntry))
            {
                if (m.EntryID is 0)
                    m.EntryID = ++_nextEntryID;
                entries.Add(new JsonObject
                {
                    ["id"] = m.EntryID,
                    ["status"] = m.Status,
                    ["progress"] = m.Progress,
                    ["repeat"] = m.Repeat,
                    ["startedAt"] = JsonNode.Parse(DateJson(m.StartedAt)),
                    ["completedAt"] = JsonNode.Parse(DateJson(m.CompletedAt)),
                    ["media"] = new JsonObject { ["id"] = id, ["episodes"] = m.Episodes, ["status"] = m.MediaStatus },
                });
            }

            var lists = new JsonArray(new JsonObject { ["entries"] = entries });
            return Json(new JsonObject { ["data"] = new JsonObject { ["MediaListCollection"] = new JsonObject { ["hasNextChunk"] = false, ["lists"] = lists } } }.ToJsonString());
        }

        if (query.Contains("Page("))
        {
            var found = new JsonArray();
            foreach (var idNode in variables["ids"]!.AsArray())
            {
                var id = idNode!.GetValue<int>();
                if (Media.TryGetValue(id, out var m))
                    found.Add(new JsonObject { ["id"] = id, ["episodes"] = m.Episodes, ["status"] = m.MediaStatus });
            }

            return Json(new JsonObject { ["data"] = new JsonObject { ["Page"] = new JsonObject { ["media"] = found } } }.ToJsonString());
        }

        if (query.Contains("DeleteMediaListEntry"))
        {
            var entryID = variables["id"]!.GetValue<int>();
            var gone = Media.Values.FirstOrDefault(m => m.HasEntry && m.EntryID == entryID);
            if (gone is null)
                return Json("""{"data":{"DeleteMediaListEntry":null},"errors":[{"message":"Not Found.","status":404}]}""", HttpStatusCode.NotFound);
            (gone.Status, gone.Progress, gone.Repeat, gone.EntryID, gone.StartedAt, gone.CompletedAt) = (null, 0, 0, 0, FuzzyDate.None, FuzzyDate.None);
            return Json("""{"data":{"DeleteMediaListEntry":{"deleted":true}}}""");
        }

        if (query.TrimStart().StartsWith("mutation"))
        {
            var id = variables["mediaId"]!.GetValue<int>();
            var anime = Media[id];
            if (!anime.HasEntry)
                anime.EntryID = ++_nextEntryID;
            if (variables["status"] is { } status)
                anime.Status = status.GetValue<string>();
            else
                anime.Status ??= "CURRENT";
            if (variables["progress"] is { } progress)
                anime.Progress = progress.GetValue<int>();
            if (variables["repeat"] is { } repeat)
                anime.Repeat = repeat.GetValue<int>();
            if (variables.ContainsKey("startedAt"))
                anime.StartedAt = ReadDate(variables["startedAt"]);
            if (variables.ContainsKey("completedAt"))
                anime.CompletedAt = ReadDate(variables["completedAt"]);
            anime.UpdatedAt = Now?.Invoke();
            if (LostAnswers > 0)
            {
                LostAnswers--;
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }

            return Json("{\"data\":{\"SaveMediaListEntry\":{\"id\":1,\"status\":\"" + anime.Status + "\",\"progress\":" + anime.Progress + ",\"repeat\":" + anime.Repeat + "}}}");
        }

        var mediaID = variables["id"]!.GetValue<int>();
        if (!Media.TryGetValue(mediaID, out var media))
            return Json("""{"data":{"Media":null},"errors":[{"message":"Not Found.","status":404}]}""", HttpStatusCode.NotFound);
        var entry = media.HasEntry
            ? $$$"""{"id":{{{(media.EntryID is 0 ? media.EntryID = ++_nextEntryID : media.EntryID)}}},"status":"{{{media.Status}}}","progress":{{{media.Progress}}},"repeat":{{{media.Repeat}}},"startedAt":{{{DateJson(media.StartedAt)}}},"completedAt":{{{DateJson(media.CompletedAt)}}},"score":{{{media.Score.ToString(System.Globalization.CultureInfo.InvariantCulture)}}},"notes":{{{(media.Notes is null ? "null" : "\"" + media.Notes + "\"")}}}{{{(media.UpdatedAt is { } updated ? ",\"updatedAt\":" + updated.ToUnixTimeSeconds() : "")}}}}"""
            : "null";
        var episodes = media.Episodes?.ToString() ?? "null";
        return Json("{\"data\":{\"Media\":{\"id\":" + mediaID + ",\"episodes\":" + episodes + ",\"status\":\"" + media.MediaStatus + "\",\"mediaListEntry\":" + entry + "}}}");
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static FuzzyDate ReadDate(JsonNode? node)
        => node is JsonObject o ? new FuzzyDate(o["year"]?.GetValue<int?>(), o["month"]?.GetValue<int?>(), o["day"]?.GetValue<int?>()) : FuzzyDate.None;

    private static string DateJson(FuzzyDate d)
        => $"{{\"year\":{d.Year?.ToString() ?? "null"},\"month\":{d.Month?.ToString() ?? "null"},\"day\":{d.Day?.ToString() ?? "null"}}}";
}

internal sealed class FakeMappings(Dictionary<int, IReadOnlyList<MappingTarget>> data) : IMappingSource
{
    public int Calls { get; private set; }

    public Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(data.GetValueOrDefault(anidbAnimeID) ?? []);
    }
}

/// <summary>Records log lines.</summary>
internal sealed class ListLogger : ILogger
{
    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Lines.Add($"{logLevel}: {formatter(state, exception)}");
}

internal static class Make
{
    public static readonly Func<TimeSpan, CancellationToken, Task> NoDelay = (_, _) => Task.CompletedTask;

    public static (AnilistClient Client, FakeAnilist Fake) Client()
    {
        var fake = new FakeAnilist();
        var http = new HttpClient(fake);
        var gate = new RequestGate(() => 90, TimeProvider.System, NoDelay);
        return (new AnilistClient(() => http, gate, NoDelay), fake);
    }

    public static TrackerSyncUserConfiguration Settings(bool dryRun = false, string? token = FakeAnilist.Token, bool rewatches = false, bool enabled = true)
        => new() { Enabled = enabled, DryRun = dryRun, AccessToken = token, SyncRewatches = rewatches };

    public static SeriesSnapshot Snapshot(int anidbID, IEnumerable<int> watched, int trigger, bool repeat = false, IReadOnlyList<int>? links = null)
        => new("Test Anime", anidbID, links ?? [], watched.ToDictionary(n => n, n => (DateTime?)new DateTime(2026, 11, n % 28 + 1)), trigger, repeat);

    public static SyncService Sync(ITrackerService client, IMappingSource mappings, TrackerSyncConfiguration? config = null, ILogger? logger = null)
        => new(client, mappings, () => config ?? new TrackerSyncConfiguration(), logger ?? NullLogger.Instance);
}
