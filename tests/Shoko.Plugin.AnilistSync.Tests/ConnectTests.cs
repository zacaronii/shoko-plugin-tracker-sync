// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.AspNetCore.Http;
using Shoko.Abstractions.User;

namespace Shoko.Plugin.AnilistSync.Tests;

public class ConnectTests
{
    private static readonly Uri Shoko = new("http://192.0.2.10:8111/");

    private sealed class World
    {
        public required ConnectService Connect { get; init; }
        public required FakeAnilist Anilist { get; init; }
        public required FakeMal Mal { get; init; }
        public required MemoryStore Store { get; init; }
        public required ListLogger Log { get; init; }
        public required ManualClock Clock { get; init; }
        public required AnilistSyncConfiguration Config { get; init; }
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
        var url = w.Connect.Start(w.Alice, "anilist", Shoko);

        Assert.StartsWith(AnilistClient.AuthorizeUrl + "?", url);
        var q = Query(url);
        Assert.Equal("4242", q["client_id"]);
        Assert.Equal("code", q["response_type"]);
        Assert.Equal("http://192.0.2.10:8111/plugin/anilist-sync/callback", q["redirect_uri"]);
        Assert.True(q["state"].Length >= 40);
        Assert.Equal(1, w.Connect.PendingCount);
    }

    [Fact]
    public void Start_UsesTheConfiguredCallbackBase()
    {
        var w = Setup();
        w.Config.CallbackBaseUrl = "http://shoko.example.test:8111/";
        Assert.Equal("http://shoko.example.test:8111/plugin/anilist-sync/callback", Query(w.Connect.Start(w.Alice, "anilist", Shoko))["redirect_uri"]);
    }

    [Fact]
    public void Start_WithoutClient_IsRefused()
    {
        var w = Setup();
        w.Config.AnilistClientID = "";
        Assert.Throws<ConnectException>(() => w.Connect.Start(w.Alice, "anilist", Shoko));
        w.Config.AnilistClientID = "4242";
        w.Config.AnilistClientSecret = null;
        Assert.Throws<ConnectException>(() => w.Connect.Start(w.Alice, "anilist", Shoko));
        Assert.Throws<ConnectException>(() => w.Connect.Start(w.Alice, "kitsu", Shoko));
        Assert.Equal(0, w.Connect.PendingCount);
    }

    [Fact]
    public async Task Callback_SavesTheTokenToTheUserWhoStarted()
    {
        var w = Setup();
        var state = Query(w.Connect.Start(w.Alice, "anilist", Shoko))["state"];

        var result = await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("Connected as AniViewer.", result.Message);
        Assert.Equal(FakeAnilist.Token, w.Store.Get(1).AccessToken);
        Assert.Equal("AniViewer", w.Store.Get(1).AnilistName);
        Assert.True(w.Store.Get(1).Enabled);
        Assert.True(w.Store.Get(1).DryRun);
        Assert.False(w.Store.Data.ContainsKey(2));
        var exchange = Assert.Single(w.Anilist.TokenRequests);
        Assert.Equal("http://192.0.2.10:8111/plugin/anilist-sync/callback", exchange["redirect_uri"]!.GetValue<string>());
    }

    [Fact]
    public async Task Callback_TwoUsers_EachGetsTheirOwn()
    {
        var w = Setup();
        var bobState = Query(w.Connect.Start(w.Bob, "anilist", Shoko))["state"];
        Query(w.Connect.Start(w.Alice, "anilist", Shoko));

        Assert.True((await w.Connect.CompleteAsync(bobState, FakeAnilist.GoodCode, null, TestContext.Current.CancellationToken)).Success);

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
        var good = Query(w.Connect.Start(w.Alice, "anilist", Shoko))["state"];

        var result = await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Empty(w.Anilist.TokenRequests);
        Assert.Empty(w.Store.Data);
        // A wrong guess does not spend the real attempt.
        Assert.True((await w.Connect.CompleteAsync(good, FakeAnilist.GoodCode, null, TestContext.Current.CancellationToken)).Success);
    }

    [Fact]
    public async Task Callback_StateIsSingleUse()
    {
        var w = Setup();
        var state = Query(w.Connect.Start(w.Alice, "anilist", Shoko))["state"];
        Assert.True((await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, TestContext.Current.CancellationToken)).Success);

        Assert.False((await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, TestContext.Current.CancellationToken)).Success);
        Assert.Single(w.Anilist.TokenRequests);
    }

    [Fact]
    public async Task Callback_ExpiredState_IsRefused()
    {
        var w = Setup();
        var state = Query(w.Connect.Start(w.Alice, "anilist", Shoko))["state"];
        w.Clock.Now += ConnectService.StateLifetime + TimeSpan.FromSeconds(1);

        Assert.False((await w.Connect.CompleteAsync(state, FakeAnilist.GoodCode, null, TestContext.Current.CancellationToken)).Success);
        Assert.Empty(w.Anilist.TokenRequests);
        Assert.Empty(w.Store.Data);
    }

    [Fact]
    public async Task Callback_DeniedOrBadCode_SavesNothing()
    {
        var w = Setup();
        var denied = Query(w.Connect.Start(w.Alice, "anilist", Shoko))["state"];
        var r1 = await w.Connect.CompleteAsync(denied, null, "access_denied", TestContext.Current.CancellationToken);
        Assert.False(r1.Success);
        Assert.Contains("access_denied", r1.Message);

        var bad = Query(w.Connect.Start(w.Alice, "anilist", Shoko))["state"];
        var r2 = await w.Connect.CompleteAsync(bad, "wrong-code", null, TestContext.Current.CancellationToken);
        Assert.False(r2.Success);
        Assert.Empty(w.Store.Data);
    }

    [Fact]
    public async Task Mal_ConnectUsesPkceAndSavesTheRefreshToken()
    {
        var w = Setup();
        var url = w.Connect.Start(w.Alice, "mal", Shoko);
        var q = Query(url);
        Assert.StartsWith(MalClient.AuthorizeUrl + "?", url);
        Assert.Equal("plain", q["code_challenge_method"]);
        Assert.Equal("mal-client-id", q["client_id"]);
        Assert.True(Pkce.IsValidVerifier(q["code_challenge"]));
        // With plain, the challenge is the verifier; the exchange must send the same one.
        w.Mal.ExpectedVerifier = q["code_challenge"];

        var result = await w.Connect.CompleteAsync(q["state"], FakeMal.GoodCode, null, TestContext.Current.CancellationToken);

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
        var a = Query(w.Connect.Start(w.Alice, "anilist", Shoko));
        var anilist = await w.Connect.CompleteAsync(a["state"], FakeAnilist.GoodCode, null, TestContext.Current.CancellationToken);
        var m = Query(w.Connect.Start(w.Alice, "mal", Shoko));
        w.Mal.ExpectedVerifier = m["code_challenge"];
        var mal = await w.Connect.CompleteAsync(m["state"], FakeMal.GoodCode, null, TestContext.Current.CancellationToken);
        var refused = await w.Connect.CompleteAsync("nope", FakeMal.GoodCode, null, TestContext.Current.CancellationToken);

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
