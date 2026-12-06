// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.User;

namespace Shoko.Plugin.TrackerSync.Tests;

public class ConnectTests
{
    private static readonly Uri Shoko = new("http://192.0.2.10:8111/");

    // The nonce the starting browser holds in its cookie.
    private static readonly string Nonce = Pkce.NewState();

    private sealed class World
    {
        public required ConnectService Connect { get; init; }
        public required FakeAnilist Anilist { get; init; }
        public required FakeMal Mal { get; init; }
        public required MemoryStore Store { get; init; }
        public required ListLogger Log { get; init; }
        public required ManualClock Clock { get; init; }
        public required TrackerSyncConfiguration Config { get; init; }
        public IUser Alice { get; } = MalMake.User(1, "alice");
        public IUser Bob { get; } = MalMake.User(2, "bob");
    }

    private static World Setup()
    {
        var (anilist, anilistFake) = Make.Client();
        var clock = new ManualClock();
        var (mal, malFake) = MalMake.Client(clock);
        var store = new MemoryStore();
        var log = new ListLogger();
        var config = MalMake.Config();
        IUser? alice = null, bob = null;
        var world = new World
        {
            Connect = new ConnectService([anilist, mal], () => config, store, id => id switch { 1 => alice, 2 => bob, _ => null }, clock, log),
            Anilist = anilistFake,
            Mal = malFake,
            Store = store,
            Log = log,
            Clock = clock,
            Config = config,
        };
        alice = world.Alice;
        bob = world.Bob;
        return world;
    }

    private static Dictionary<string, string> Query(string url)
        => new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

    [Fact]
    public void Start_Anilist_SendsToTheAuthorizePageWithStateAndCallback()
    {
        var w = Setup();
        var url = w.Connect.Start(w.Alice, "anilist", Shoko, Nonce);

        Assert.StartsWith(AnilistClient.AuthorizeUrl + "?", url);
        var q = Query(url);
        Assert.Equal("4242", q["client_id"]);
        Assert.Equal("code", q["response_type"]);
        Assert.Equal("http://192.0.2.10:8111/plugin/tracker-sync/callback", q["redirect_uri"]);
        Assert.True(q["state"].Length >= 40);
        Assert.Equal(1, w.Connect.PendingCount);
    }

    [Fact]
    public void Start_UsesTheConfiguredCallbackBase()
    {
        var w = Setup();
        w.Config.CallbackBaseUrl = "https://shoko.example.test/";
        // Behind a reverse proxy Shoko itself may see plain http on another port.
        Assert.Equal("https://shoko.example.test/plugin/tracker-sync/callback", Query(w.Connect.Start(w.Alice, "anilist", new Uri("http://shoko.example.test:8111/"), Nonce))["redirect_uri"]);
    }

    [Fact]
    public void Start_WithoutClient_IsRefused()
    {
        var w = Setup();
        w.Config.AnilistClientID = "";
        Assert.Throws<ConnectException>(() => w.Connect.Start(w.Alice, "anilist", Shoko, Nonce));
        w.Config.AnilistClientID = "4242";
        w.Config.AnilistClientSecret = null;
        Assert.Throws<ConnectException>(() => w.Connect.Start(w.Alice, "anilist", Shoko, Nonce));
        Assert.Throws<ConnectException>(() => w.Connect.Start(w.Alice, "kitsu", Shoko, Nonce));
        Assert.Equal(0, w.Connect.PendingCount);
    }

    [Fact]
    public async Task Callback_SavesTheTokenToTheUserWhoStarted()
    {
        var w = Setup();
        var state = Query(w.Connect.Start(w.Alice, "anilist", Shoko, Nonce))["state"];

        var result = await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("Connected as AniViewer.", result.Message);
        Assert.Equal(FakeAnilist.Token, w.Store.Get(1).AccessToken);
        Assert.Equal("AniViewer", w.Store.Get(1).AnilistName);
        Assert.True(w.Store.Get(1).Enabled);
        Assert.True(w.Store.Get(1).DryRun);
        Assert.False(w.Store.Data.ContainsKey(2));
        var exchange = Assert.Single(w.Anilist.TokenRequests);
        Assert.Equal("http://192.0.2.10:8111/plugin/tracker-sync/callback", exchange["redirect_uri"]!.GetValue<string>());
    }

    [Fact]
    public async Task Callback_TwoUsers_EachGetsTheirOwn()
    {
        var w = Setup();
        var bobState = Query(w.Connect.Start(w.Bob, "anilist", Shoko, Nonce))["state"];
        Query(w.Connect.Start(w.Alice, "anilist", Shoko, Nonce));

        Assert.True((await w.Connect.CompleteAsync(bobState, FakeAnilist.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken)).Success);

        Assert.Equal(FakeAnilist.Token, w.Store.Get(2).AccessToken);
        Assert.False(w.Store.Data.ContainsKey(1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-the-state")]
    public async Task Callback_MissingOrWrongState_IsRefused(string? state)
    {
        var w = Setup();
        var good = Query(w.Connect.Start(w.Alice, "anilist", Shoko, Nonce))["state"];

        var result = await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Empty(w.Anilist.TokenRequests);
        Assert.Empty(w.Store.Data);
        // A wrong guess does not spend the real attempt.
        Assert.True((await w.Connect.CompleteAsync(good, FakeAnilist.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken)).Success);
    }

    [Fact]
    public async Task Callback_StateIsSingleUse()
    {
        var w = Setup();
        var state = Query(w.Connect.Start(w.Alice, "anilist", Shoko, Nonce))["state"];
        Assert.True((await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken)).Success);

        Assert.False((await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken)).Success);
        Assert.Single(w.Anilist.TokenRequests);
    }

    [Fact]
    public async Task Callback_ExpiredState_IsRefused()
    {
        var w = Setup();
        var state = Query(w.Connect.Start(w.Alice, "anilist", Shoko, Nonce))["state"];
        w.Clock.Now += ConnectService.StateLifetime + TimeSpan.FromSeconds(1);

        Assert.False((await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken)).Success);
        Assert.Empty(w.Anilist.TokenRequests);
        Assert.Empty(w.Store.Data);
    }

    [Fact]
    public async Task Callback_DeniedOrBadCode_SavesNothing()
    {
        var w = Setup();
        var denied = Query(w.Connect.Start(w.Alice, "anilist", Shoko, Nonce))["state"];
        var r1 = await w.Connect.CompleteAsync(denied, null, "access_denied", _ => Nonce, TestContext.Current.CancellationToken);
        Assert.False(r1.Success);
        Assert.Contains("access_denied", r1.Message);

        var bad = Query(w.Connect.Start(w.Alice, "anilist", Shoko, Nonce))["state"];
        var r2 = await w.Connect.CompleteAsync(bad, "wrong-code", null, _ => Nonce, TestContext.Current.CancellationToken);
        Assert.False(r2.Success);
        Assert.Empty(w.Store.Data);
    }

    [Fact]
    public async Task Mal_ConnectUsesPkceAndSavesTheRefreshToken()
    {
        var w = Setup();
        var url = w.Connect.Start(w.Alice, "mal", Shoko, Nonce);
        var q = Query(url);
        Assert.StartsWith(MalClient.AuthorizeUrl + "?", url);
        Assert.Equal("plain", q["code_challenge_method"]);
        Assert.Equal("mal-client-id", q["client_id"]);
        Assert.True(Pkce.IsValidVerifier(q["code_challenge"]));
        // With plain, the challenge is the verifier; the exchange must send the same one.
        w.Mal.ExpectedVerifier = q["code_challenge"];

        var result = await w.Connect.CompleteAsync(q["state"], FakeMal.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        Assert.Equal("Connected as MalViewer.", result.Message);
        var saved = w.Store.Get(1);
        Assert.Equal(FakeMal.Token, saved.MalAccessToken);
        Assert.Equal(FakeMal.RefreshToken, saved.MalRefreshToken);
        Assert.Equal(w.Clock.Now + TimeSpan.FromSeconds(2678400), saved.MalTokenExpiresAt);
        Assert.True(saved.MalEnabled);
        Assert.True(saved.MalDryRun);
        Assert.Null(saved.AccessToken);
        var exchange = Assert.Single(w.Mal.TokenRequests);
        Assert.Equal(q["code_challenge"], exchange.Form["code_verifier"]);
        Assert.Equal("mal-client-secret", exchange.Form["client_secret"]);
    }

    [Fact]
    public async Task Tokens_AreNeverLoggedOrShown()
    {
        var w = Setup();
        var a = Query(w.Connect.Start(w.Alice, "anilist", Shoko, Nonce));
        var anilist = await w.Connect.CompleteAsync(a["state"], FakeAnilist.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken);
        var m = Query(w.Connect.Start(w.Alice, "mal", Shoko, Nonce));
        w.Mal.ExpectedVerifier = m["code_challenge"];
        var mal = await w.Connect.CompleteAsync(m["state"], FakeMal.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken);
        var refused = await w.Connect.CompleteAsync("nope", FakeMal.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken);

        var secrets = new[] { FakeAnilist.Token, FakeMal.Token, FakeMal.RefreshToken, "anilist-refresh", FakeAnilist.ClientSecret, "mal-client-secret", m["code_challenge"], a["state"], FakeAnilist.GoodCode };
        var shown = new[] { anilist, mal, refused }.SelectMany(r => new[] { r.Message, ConnectPages.Result(r) }).ToList();
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(w.Log.Lines, l => l.Contains(secret));
            Assert.DoesNotContain(shown, s => s.Contains(secret));
        }

        var connections = w.Connect.GetConnections(w.Alice);
        Assert.DoesNotContain(FakeMal.Token, connections.ToString());
        Assert.All(connections, c => Assert.True(c.Connected));
        Assert.Contains(w.Log.Lines, l => l.Contains("Connected alice to MyAnimeList as MalViewer."));
    }

    [Fact]
    public void Disconnect_ClearsTheTokens()
    {
        var w = Setup();
        w.Store.Data[1] = new() { AccessToken = "x", Enabled = true, MalAccessToken = "y", MalRefreshToken = "z", MalEnabled = true };
        w.Connect.Disconnect(w.Alice, "mal");
        Assert.Null(w.Store.Get(1).MalAccessToken);
        Assert.Null(w.Store.Get(1).MalRefreshToken);
        Assert.False(w.Store.Get(1).MalEnabled);
        Assert.Equal("x", w.Store.Get(1).AccessToken);
    }

    [Fact]
    public void Switches_ArePerTracker()
    {
        var w = Setup();
        w.Connect.SetSwitches(w.Alice, "mal", enabled: true, dryRun: false);
        Assert.True(w.Store.Get(1).MalEnabled);
        Assert.False(w.Store.Get(1).MalDryRun);
        Assert.True(w.Store.Get(1).DryRun);
        Assert.False(w.Store.Get(1).Enabled);
    }

    // ---- Browser binding ------------------------------------------------------

    [Fact]
    public async Task Callback_InAnotherBrowser_IsRefused_AndTheStateIsSpent()
    {
        var w = Setup();
        // Someone starts Connect and sends the authorize link to Alice, whose browser has no (or another) nonce.
        var state = Query(w.Connect.Start(w.Bob, "anilist", Shoko, Nonce))["state"];

        var none = await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, _ => null, TestContext.Current.CancellationToken);
        Assert.False(none.Success);
        Assert.Contains("another browser", none.Message);
        Assert.Empty(w.Anilist.TokenRequests);
        Assert.Empty(w.Store.Data);

        var other = Query(w.Connect.Start(w.Bob, "anilist", Shoko, Nonce))["state"];
        Assert.False((await w.Connect.CompleteAsync(other, FakeAnilist.GoodCode, null, _ => Pkce.NewState(), TestContext.Current.CancellationToken)).Success);
        // Spent: the right browser cannot use it afterwards either.
        Assert.False((await w.Connect.CompleteAsync(other, FakeAnilist.GoodCode, null, _ => Nonce, TestContext.Current.CancellationToken)).Success);
        Assert.Empty(w.Anilist.TokenRequests);
    }

    [Fact]
    public void Start_WithoutANonce_OrOnAnotherAddressThanTheCallback_IsRefused()
    {
        var w = Setup();
        Assert.Throws<ConnectException>(() => w.Connect.Start(w.Alice, "anilist", Shoko, "short"));
        w.Config.CallbackBaseUrl = "https://shoko.example.test";
        var ex = Assert.Throws<ConnectException>(() => w.Connect.Start(w.Alice, "anilist", Shoko, Nonce));
        Assert.Contains("https://shoko.example.test", ex.Message);
        Assert.NotEmpty(w.Connect.Start(w.Alice, "anilist", new Uri("http://shoko.example.test:8111/"), Nonce));
    }

    [Fact]
    public void ExclusionsAndOptions_ThroughTheApi()
    {
        var w = Setup();
        var recent = new RecentSyncLog();
        recent.Add(1, new RecentSync(w.Clock.Now, "AniList", "Some Show", 4242, "3", "updated"));
        var controller = Controller(w, Http(), recent: recent);

        Assert.IsType<NoContentResult>(controller.SetExclusion(new ExclusionChange { AnidbID = 4242 }));
        Assert.IsType<NoContentResult>(controller.SetExclusion(new ExclusionChange { AnidbID = 7 }));
        Assert.IsType<NoContentResult>(controller.SetExclusion(new ExclusionChange { AnidbID = 7, Exclude = false }));
        Assert.IsType<BadRequestObjectResult>(controller.SetExclusion(new ExclusionChange { AnidbID = 0 }));
        Assert.Equal([4242], w.Store.Get(1).ExcludedAnidbIDs);

        Assert.IsType<NoContentResult>(controller.SaveOptions(new SyncOptions { ResumePausedDropped = true }));
        Assert.True(w.Store.Get(1).ResumePausedDropped);
        Assert.False(w.Store.Get(1).SyncRewatches);

        var status = controller.GetStatus().Value!;
        Assert.Equal(new ExcludedSeries(4242, "Some Show"), Assert.Single(status.Excluded!));
        Assert.True(status.Options!.ResumePausedDropped);
        Assert.False(status.Options.MakeNewEntriesPrivate);
        Assert.Single(status.Recent!);
    }

    [Fact]
    public void ClientsEndpoints_NonAdmin_Is403()
    {
        var w = Setup();
        var controller = Controller(w, Http(), admin: false);
        Assert.IsType<ForbidResult>(controller.GetClients().Result);
        Assert.IsType<ForbidResult>(controller.SaveClients(new ClientSettingsUpdate { AnilistClientID = "evil", CallbackBaseUrl = "https://evil.example" }));
        Assert.Equal("4242", w.Config.AnilistClientID);
    }

    [Fact]
    public void Endpoints_WithoutAShokoUser_Are401()
    {
        var w = Setup();
        var http = Http();
        var controller = Controller(w, http);
        http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
        Assert.IsType<UnauthorizedResult>(controller.GetClients().Result);
        Assert.IsType<UnauthorizedResult>(controller.GetStatus().Result);
        Assert.IsType<UnauthorizedResult>(controller.Start("anilist").Result);
        Assert.IsType<UnauthorizedResult>(controller.SetExclusion(new ExclusionChange { AnidbID = 1 }));
    }

    [Theory]
    [InlineData("http", "shoko.lan:8111", "", "http://shoko.lan:8111/plugin/tracker-sync/callback")]
    [InlineData("https", "shoko.example.test", "", "https://shoko.example.test/plugin/tracker-sync/callback")]
    [InlineData("https", "example.test", "/shoko", "https://example.test/shoko/plugin/tracker-sync/callback")]
    public void CallbackUrl_IsBuiltFromTheHostHeader(string scheme, string host, string pathBase, string expected)
    {
        var w = Setup();
        var http = Http(scheme, host);
        http.Request.PathBase = pathBase;
        Assert.Equal(expected, Controller(w, http).GetStatus().Value!.CallbackUrl);
    }

    private static ConnectController Controller(World w, DefaultHttpContext http, bool admin = false, RecentSyncLog? recent = null)
    {
        var users = new Moq.Mock<Shoko.Abstractions.User.Services.IUserService>();
        var alice = new Moq.Mock<IUser>();
        alice.Setup(u => u.LocalID).Returns(1);
        alice.Setup(u => u.Username).Returns("alice");
        alice.Setup(u => u.IsAdmin).Returns(admin);
        users.Setup(u => u.GetUserByID(1)).Returns(alice.Object);
        http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "1")], "test"));
        var configuration = new Shoko.Abstractions.Config.ConfigurationProvider<TrackerSyncConfiguration>(new Moq.Mock<Shoko.Abstractions.Config.Services.IConfigurationService>().Object);
        return new ConnectController(w.Connect, users.Object, configuration, recent ?? new RecentSyncLog()) { ControllerContext = new() { HttpContext = http } };
    }

    private static DefaultHttpContext Http(string scheme = "http", string host = "192.168.1.10:8111", string? cookie = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = scheme;
        http.Request.Host = new HostString(host);
        if (cookie is not null)
            http.Request.Headers.Cookie = cookie;
        return http;
    }

    [Fact]
    public void StartEndpoint_SetsAnHttpOnlyLaxCookie_ForTheWholeSite()
    {
        var w = Setup();
        var http = Http();
        var result = Controller(w, http).Start("anilist");

        Assert.NotNull(result.Value);
        var setCookie = http.Response.Headers.SetCookie.ToString();
        Assert.StartsWith(ConnectService.NonceCookieName("anilist") + "=", setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secure", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StartEndpoint_OverHttps_IsSecure_AndReusesTheBrowsersNonce()
    {
        var w = Setup();
        var existing = Pkce.NewState();
        var http = Http("https", "192.0.2.10", $"{ConnectService.NonceCookieName("mal")}={existing}");
        Controller(w, http).Start("mal");
        var setCookie = http.Response.Headers.SetCookie.ToString();
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(existing, setCookie);
    }

    [Fact]
    public async Task CallbackEndpoint_ReadsTheNonceCookie()
    {
        var w = Setup();
        var http = Http();
        var url = Controller(w, http).Start("anilist").Value!.Url;
        var nonce = http.Response.Headers.SetCookie.ToString().Split(';')[0].Split('=', 2)[1];

        var withCookie = new ConnectPageController(w.Connect) { ControllerContext = new() { HttpContext = Http(cookie: $"{ConnectService.NonceCookieName("anilist")}={nonce}") } };
        var page = await withCookie.Callback(FakeAnilist.GoodCode, Query(url)["state"], null, TestContext.Current.CancellationToken);
        Assert.Equal(StatusCodes.Status200OK, page.StatusCode);
        Assert.Equal(FakeAnilist.Token, w.Store.Get(1).AccessToken);
    }

    [Fact]
    public async Task CallbackPage_WithoutState_Is400AndNotCached()
    {
        var w = Setup();
        var controller = new ConnectPageController(w.Connect) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };

        var page = await controller.Callback("some-code", null, null, TestContext.Current.CancellationToken);

        Assert.Equal(StatusCodes.Status400BadRequest, page.StatusCode);
        Assert.StartsWith("text/html", page.ContentType);
        Assert.Contains("Not connected", page.Content);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-referrer", controller.Response.Headers["Referrer-Policy"].ToString());
        Assert.Empty(w.Anilist.TokenRequests);
    }

    [Fact]
    public void ConnectPage_NeverTellsUsersToPutTheApiKeyInTheAddress()
        => Assert.DoesNotContain("?apikey=", ConnectPages.ConnectHtml, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void CallbackPage_ShowsTheAccountName_Escaped()
    {
        var page = ConnectPages.Result(new ConnectResult(true, "AniList", "Connected as <b>x</b>.", "<b>x</b>"));
        Assert.Contains("Connected as &lt;b&gt;x&lt;/b&gt;.", page);
        Assert.DoesNotContain("<b>x</b>", page);
    }
}

public class PkceTests
{
    [Fact]
    public void Verifier_IsLongAndUnreserved()
    {
        var verifier = Pkce.NewVerifier();
        Assert.Equal(128, verifier.Length);
        Assert.True(Pkce.IsValidVerifier(verifier));
        Assert.Matches("^[A-Za-z0-9._~-]+$", verifier);
        Assert.NotEqual(verifier, Pkce.NewVerifier());
    }

    [Fact]
    public void PlainChallenge_IsTheVerifier()
    {
        var verifier = Pkce.NewVerifier(43);
        Assert.Equal(verifier, Pkce.PlainChallenge(verifier));
    }

    [Theory]
    [InlineData(42)]
    [InlineData(129)]
    public void Verifier_LengthIsChecked(int length)
        => Assert.Throws<ArgumentOutOfRangeException>(() => Pkce.NewVerifier(length));

    [Fact]
    public void IsValidVerifier_RejectsBadOnes()
    {
        Assert.False(Pkce.IsValidVerifier(null));
        Assert.False(Pkce.IsValidVerifier(new string('a', 42)));
        Assert.False(Pkce.IsValidVerifier(new string('a', 50) + "+"));
        Assert.True(Pkce.IsValidVerifier(new string('a', 43)));
    }

    [Fact]
    public void State_IsUrlSafeAndUnique()
    {
        var state = Pkce.NewState();
        Assert.Matches("^[A-Za-z0-9_-]{43}$", state);
        Assert.NotEqual(state, Pkce.NewState());
    }
}
