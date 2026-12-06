// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.User;

namespace Shoko.Plugin.TrackerSync.Tests;

public class PublicAddressTests
{
    private static HttpRequest Request(string scheme, string host, params (string Name, string Value)[] headers)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = scheme;
        http.Request.Host = new HostString(host);
        foreach (var (name, value) in headers)
            http.Request.Headers[name] = value;
        return http.Request;
    }

    [Theory]
    // A reverse proxy's headers win over what Shoko sees.
    [InlineData("http", "shoko:8111", "X-Forwarded-Proto", "https", "X-Forwarded-Host", "shoko.example.com", "https://shoko.example.com/")]
    [InlineData("http", "shoko.example.com", "X-Forwarded-Proto", "https", null, null, "https://shoko.example.com/")]
    [InlineData("http", "shoko:8111", "X-Forwarded-Proto", "https, http", "X-Forwarded-Host", "shoko.example.com:8443, shoko:8111", "https://shoko.example.com:8443/")]
    [InlineData("http", "shoko:8111", "Forwarded", "for=192.0.2.60;proto=https;host=shoko.example.com, for=10.0.0.2", null, null, "https://shoko.example.com/")]
    [InlineData("http", "shoko:8111", "Forwarded", "proto=\"https\";host=\"shoko.example.com\"", "X-Forwarded-Proto", "http", "https://shoko.example.com/")]
    // A proxy that says http is believed, even for a public name.
    [InlineData("http", "shoko.example.com", "X-Forwarded-Proto", "http", null, null, "http://shoko.example.com/")]
    // Garbage is ignored.
    [InlineData("http", "192.168.1.10:8111", "X-Forwarded-Proto", "gopher", "X-Forwarded-Host", "evil.example/path", "http://192.168.1.10:8111/")]
    // No headers: a public host is https, a local one keeps http.
    [InlineData("http", "shoko.example.com", null, null, null, null, "https://shoko.example.com/")]
    [InlineData("http", "203.0.113.5:8111", null, null, null, null, "https://203.0.113.5:8111/")]
    [InlineData("http", "localhost:8111", null, null, null, null, "http://localhost:8111/")]
    [InlineData("http", "127.0.0.1:8111", null, null, null, null, "http://127.0.0.1:8111/")]
    [InlineData("http", "127.4.5.6:8111", null, null, null, null, "http://127.4.5.6:8111/")]
    [InlineData("http", "[::1]:8111", null, null, null, null, "http://[::1]:8111/")]
    [InlineData("http", "10.1.2.3:8111", null, null, null, null, "http://10.1.2.3:8111/")]
    [InlineData("http", "172.20.0.5:8111", null, null, null, null, "http://172.20.0.5:8111/")]
    [InlineData("http", "192.168.1.10:8111", null, null, null, null, "http://192.168.1.10:8111/")]
    [InlineData("http", "shoko.lan:8111", null, null, null, null, "http://shoko.lan:8111/")]
    [InlineData("http", "tower:8111", null, null, null, null, "http://tower:8111/")]
    // An https request stays https anywhere.
    [InlineData("https", "192.168.1.10", null, null, null, null, "https://192.168.1.10/")]
    public void Of_HonoursTheProxy_ElseHttpsForPublicHosts(string scheme, string host, string? h1, string? v1, string? h2, string? v2, string expected)
    {
        var headers = new List<(string, string)>();
        if (h1 is not null)
            headers.Add((h1, v1!));
        if (h2 is not null)
            headers.Add((h2, v2!));
        Assert.Equal(expected, PublicAddress.Of(Request(scheme, host, [.. headers])).ToString());
    }

    [Theory]
    [InlineData("172.15.0.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.0.2.10", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("100.101.102.103", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("2001:db8::1", false)]
    [InlineData("::ffff:192.168.1.10", true)]
    [InlineData("nas.home.arpa", true)]
    [InlineData("shoko.example.com", false)]
    [InlineData("example.local", true)]
    public void IsLocal(string host, bool expected) => Assert.Equal(expected, PublicAddress.IsLocal(host));

    [Fact]
    public void Status_BehindAProxy_ShowsTheHttpsCallback()
    {
        var (controller, _) = Controller(Request("http", "shoko:8111", ("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", "shoko.example.com")).HttpContext, admin: true);
        Assert.Equal("https://shoko.example.com/plugin/tracker-sync/callback", controller.GetStatus().Value!.CallbackUrl);
    }

    [Fact]
    public void Status_WithASavedBase_NeverReplacesIt()
    {
        var (controller, config) = Controller(Request("http", "shoko:8111", ("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", "shoko.example.com")).HttpContext, admin: true);
        config.CallbackBaseUrl = "http://192.168.1.10:8111";
        Assert.Equal("http://192.168.1.10:8111/plugin/tracker-sync/callback", controller.GetStatus().Value!.CallbackUrl);
        Assert.Equal("http://192.168.1.10:8111", config.CallbackBaseUrl);
    }

    [Fact]
    public void Start_BehindAProxy_SendsTheHttpsCallback_AndASecureCookie()
    {
        var http = Request("http", "shoko:8111", ("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", "shoko.example.com")).HttpContext;
        var (controller, _) = Controller(http);
        var url = controller.Start("anilist").Value!.Url;
        Assert.Contains(Uri.EscapeDataString("https://shoko.example.com/plugin/tracker-sync/callback"), url);
        Assert.Contains("secure", http.Response.Headers.SetCookie.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConnectPage_ShowsTheRedirectUrl_AndSaysItMustMatch()
    {
        Assert.Contains("SuggestedCallbackBaseUrl", ConnectPages.ConnectHtml);
        Assert.Contains("must match the redirect URL in each tracker's app exactly", ConnectPages.ConnectHtml);
    }

    private static (ConnectController Controller, TrackerSyncConfiguration Config) Controller(HttpContext http, bool admin = false)
    {
        var (anilist, _) = Make.Client();
        var clock = new ManualClock();
        var (mal, _) = MalMake.Client(clock);
        var config = MalMake.Config();
        var alice = new Moq.Mock<IUser>();
        alice.Setup(u => u.LocalID).Returns(1);
        alice.Setup(u => u.Username).Returns("alice");
        alice.Setup(u => u.IsAdmin).Returns(admin);
        var connect = new ConnectService([anilist, mal], () => config, new MemoryStore(), id => id == 1 ? alice.Object : null, clock, new ListLogger());
        var users = new Moq.Mock<Shoko.Abstractions.User.Services.IUserService>();
        users.Setup(u => u.GetUserByID(1)).Returns(alice.Object);
        http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "1")], "test"));
        var configService = new Moq.Mock<Shoko.Abstractions.Config.Services.IConfigurationService>();
        var configuration = new Shoko.Abstractions.Config.ConfigurationProvider<TrackerSyncConfiguration>(configService.Object);
        return (new ConnectController(connect, users.Object, configuration, new RecentSyncLog()) { ControllerContext = new() { HttpContext = http } }, config);
    }
}
