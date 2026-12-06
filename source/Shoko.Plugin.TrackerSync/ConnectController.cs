// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// The Connect API, for the signed-in Shoko user (Shoko's API key header).
/// Never returns a token.
/// </summary>
[ApiController]
[Authorize]
[Route("api/plugin/tracker-sync/connect")]
public class ConnectController(ConnectService connect, IUserService users, ConfigurationProvider<TrackerSyncConfiguration> configuration, RecentSyncLog recent) : ControllerBase
{
    /// <summary>
    /// The trackers' API clients, for an admin: the client IDs, whether each
    /// secret is set (never the secret), and the callback base address.
    /// </summary>
    [HttpGet("clients")]
    public ActionResult<ClientSettings> GetClients()
    {
        if (CurrentUser() is not { } user)
            return Unauthorized();
        if (!user.IsAdmin)
            return Forbid();
        var config = configuration.Load();
        return new ClientSettings
        {
            AnilistClientID = config.AnilistClientID,
            AnilistSecretSet = !string.IsNullOrEmpty(config.AnilistClientSecret),
            MalClientID = config.MalClientID,
            MalSecretSet = !string.IsNullOrEmpty(config.MalClientSecret),
            CallbackBaseUrl = config.CallbackBaseUrl,
            SuggestedCallbackBaseUrl = RequestBase(Request).GetLeftPart(UriPartial.Path).TrimEnd('/'),
        };
    }

    /// <summary>
    /// Saves the trackers' API clients, for an admin. A secret left empty
    /// keeps the saved one.
    /// </summary>
    /// <param name="body">The new values.</param>
    [HttpPut("clients")]
    public ActionResult SaveClients([FromBody] ClientSettingsUpdate body)
    {
        if (CurrentUser() is not { } user)
            return Unauthorized();
        if (!user.IsAdmin)
            return Forbid();
        var callback = body.CallbackBaseUrl?.Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(callback) && (!Uri.TryCreate(callback, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
            return BadRequest(new ConnectError("The callback base address must be an http or https address, such as https://shoko.example.com."));
        var config = configuration.Load(copy: true);
        config.AnilistClientID = body.AnilistClientID?.Trim() ?? string.Empty;
        config.MalClientID = body.MalClientID?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(body.AnilistClientSecret))
            config.AnilistClientSecret = body.AnilistClientSecret.Trim();
        if (!string.IsNullOrWhiteSpace(body.MalClientSecret))
            config.MalClientSecret = body.MalClientSecret.Trim();
        config.CallbackBaseUrl = string.IsNullOrEmpty(callback) ? null : callback;
        if (!configuration.Save(config))
            return BadRequest(new ConnectError("Shoko refused to save the settings."));
        return NoContent();
    }

    /// <summary>
    /// The signed-in user's tracker connections, and the callback address to
    /// register at the trackers.
    /// </summary>
    [HttpGet]
    public ActionResult<ConnectStatus> GetStatus()
    {
        if (CurrentUser() is not { } user)
            return Unauthorized();
        string? callback = null;
        try
        {
            callback = connect.CallbackUrl(RequestBase(Request));
        }
        catch (ConnectException)
        {
        }

        var excluded = connect.GetExcluded(user).Select(id => new ExcludedSeries(id, recent.NameOf(user.LocalID, id))).ToList();
        return new ConnectStatus(user.Username, callback, connect.GetConnections(user), connect.GetOptions(user), excluded, recent.Get(user.LocalID));
    }

    /// <summary>
    /// Sets the signed-in user's options for both trackers; a missing value keeps one.
    /// </summary>
    /// <param name="body">The new values.</param>
    [HttpPut("options")]
    public ActionResult SaveOptions([FromBody] SyncOptions body)
    {
        if (CurrentUser() is not { } user)
            return Unauthorized();
        connect.SetOptions(user, body);
        return NoContent();
    }

    /// <summary>
    /// Adds a series to, or takes it off, the signed-in user's never-sync list.
    /// </summary>
    /// <param name="body">The AniDB anime ID and whether to exclude it.</param>
    [HttpPost("exclusions")]
    public ActionResult SetExclusion([FromBody] ExclusionChange body)
    {
        if (CurrentUser() is not { } user)
            return Unauthorized();
        try
        {
            connect.SetExcluded(user, body.AnidbID, body.Exclude);
            return NoContent();
        }
        catch (ConnectException ex)
        {
            return BadRequest(new ConnectError(ex.Message));
        }
    }

    /// <summary>
    /// Starts connecting a tracker; gives the authorize page to open.
    /// </summary>
    /// <param name="tracker"><c>anilist</c> or <c>mal</c>.</param>
    [HttpPost("{tracker}/start")]
    public ActionResult<ConnectStart> Start([FromRoute] string tracker)
    {
        if (CurrentUser() is not { } user)
            return Unauthorized();
        try
        {
            // Bind the attempt to this browser: a random nonce in an HttpOnly cookie, which the
            // tracker's redirect back (a top-level navigation, so SameSite=Lax sends it) must bring.
            // The same nonce is reused while the cookie lives, so a page that prepares its links
            // again (on focus) keeps the earlier links working.
            var cookie = ConnectService.NonceCookieName(tracker ?? string.Empty);
            var nonce = Request.Cookies[cookie] is { } existing && ConnectService.IsValidNonce(existing) ? existing : Pkce.NewState();
            var requestBase = RequestBase(Request);
            var url = connect.Start(user, tracker!, requestBase, nonce);
            Response.Cookies.Append(cookie, nonce, NonceCookieOptions(Request, connect.CallbackUrl(requestBase)));
            return new ConnectStart(url);
        }
        catch (ConnectException ex)
        {
            return BadRequest(new ConnectError(ex.Message));
        }
    }

    /// <summary>
    /// Removes the signed-in user's tokens for a tracker and turns it off.
    /// </summary>
    /// <param name="tracker"><c>anilist</c> or <c>mal</c>.</param>
    [HttpPost("{tracker}/disconnect")]
    public ActionResult Disconnect([FromRoute] string tracker)
    {
        if (CurrentUser() is not { } user)
            return Unauthorized();
        try
        {
            connect.Disconnect(user, tracker);
            return NoContent();
        }
        catch (ConnectException ex)
        {
            return BadRequest(new ConnectError(ex.Message));
        }
    }

    /// <summary>
    /// Turns syncing and dry run on or off for the signed-in user's tracker,
    /// and sets its undo window when given.
    /// </summary>
    /// <param name="tracker"><c>anilist</c> or <c>mal</c>.</param>
    /// <param name="body">The new values.</param>
    [HttpPut("{tracker}/settings")]
    public ActionResult SaveSettings([FromRoute] string tracker, [FromBody] TrackerSwitches body)
    {
        if (CurrentUser() is not { } user)
            return Unauthorized();
        try
        {
            connect.SetSwitches(user, tracker, body.Enabled, body.DryRun, body.UndoWindowMinutes);
            return NoContent();
        }
        catch (ConnectException ex)
        {
            return BadRequest(new ConnectError(ex.Message));
        }
    }

    private IUser? CurrentUser()
        => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id > 0 ? users.GetUserByID(id) : null;

    /// <summary>
    /// The nonce cookie: HttpOnly, SameSite=Lax, Secure when the page or the
    /// callback is https, for the whole site (the start call is under
    /// <c>/api</c>, the callback under <c>/plugin</c>), for as long as a
    /// state value lives.
    /// </summary>
    internal static CookieOptions NonceCookieOptions(HttpRequest request, string callbackUrl) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = request.IsHttps || callbackUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase),
        Path = (request.PathBase.HasValue ? request.PathBase.Value!.TrimEnd('/') : string.Empty) + "/",
        MaxAge = ConnectService.StateLifetime,
        IsEssential = true,
    };

    /// <summary>The address the browser opened Shoko on; see <see cref="PublicAddress"/>.</summary>
    internal static Uri RequestBase(HttpRequest request) => PublicAddress.Of(request);
}

/// <summary>The signed-in user's connections.</summary>
/// <param name="Username">The Shoko user.</param>
/// <param name="CallbackUrl">The redirect URL to register at AniList and MyAnimeList.</param>
/// <param name="Trackers">One entry per tracker.</param>
/// <param name="Options">The user's options for both trackers.</param>
/// <param name="Excluded">The user's never-sync list.</param>
/// <param name="Recent">The user's recent syncs, newest first.</param>
public sealed record ConnectStatus(string Username, string? CallbackUrl, IReadOnlyList<TrackerConnection> Trackers, SyncOptions? Options = null, IReadOnlyList<ExcludedSeries>? Excluded = null, IReadOnlyList<RecentSync>? Recent = null);

/// <summary>A series on the never-sync list.</summary>
/// <param name="AnidbID">The AniDB anime ID.</param>
/// <param name="Name">Its name, when a recent sync showed it.</param>
public sealed record ExcludedSeries(int AnidbID, string? Name);

/// <summary>A user's options for both trackers; a <c>null</c> keeps one when saving.</summary>
public sealed class SyncOptions
{
    /// <summary>Sync rewatches.</summary>
    public bool? SyncRewatches { get; set; }

    /// <summary>Resume paused/dropped shows when you watch more.</summary>
    public bool? ResumePausedDropped { get; set; }

    /// <summary>Make new entries private (AniList).</summary>
    public bool? MakeNewEntriesPrivate { get; set; }
}

/// <summary>A change to the never-sync list.</summary>
public sealed class ExclusionChange
{
    /// <summary>The AniDB anime ID.</summary>
    public int AnidbID { get; set; }

    /// <summary><c>true</c> adds it, <c>false</c> takes it off.</summary>
    public bool Exclude { get; set; } = true;
}

/// <summary>The trackers' API clients, without the secrets.</summary>
public sealed class ClientSettings
{
    /// <summary>AniList client ID.</summary>
    public string AnilistClientID { get; set; } = string.Empty;

    /// <summary>Whether an AniList secret is saved.</summary>
    public bool AnilistSecretSet { get; set; }

    /// <summary>MyAnimeList client ID.</summary>
    public string MalClientID { get; set; } = string.Empty;

    /// <summary>Whether a MyAnimeList secret is saved.</summary>
    public bool MalSecretSet { get; set; }

    /// <summary>The callback base address, if set.</summary>
    public string? CallbackBaseUrl { get; set; }

    /// <summary>
    /// The address this request reached Shoko on, honouring a reverse proxy's
    /// forwarded headers: what an empty callback base address stands for.
    /// </summary>
    public string? SuggestedCallbackBaseUrl { get; set; }
}

/// <summary>New API client values; an empty secret keeps the saved one.</summary>
public sealed class ClientSettingsUpdate
{
    /// <summary>AniList client ID.</summary>
    public string? AnilistClientID { get; set; }

    /// <summary>AniList client secret, or empty to keep.</summary>
    public string? AnilistClientSecret { get; set; }

    /// <summary>MyAnimeList client ID.</summary>
    public string? MalClientID { get; set; }

    /// <summary>MyAnimeList client secret, or empty to keep.</summary>
    public string? MalClientSecret { get; set; }

    /// <summary>The callback base address, or empty for the address Shoko was opened on.</summary>
    public string? CallbackBaseUrl { get; set; }
}

/// <summary>A tracker's switches.</summary>
public sealed class TrackerSwitches
{
    /// <summary>Sync on.</summary>
    public bool Enabled { get; set; }

    /// <summary>Only log.</summary>
    public bool DryRun { get; set; } = true;

    /// <summary>The undo window in minutes (0, 5, 10, 30 or 60; 0 is off); <c>null</c> keeps it.</summary>
    public int? UndoWindowMinutes { get; set; }
}

/// <summary>Where to send the browser.</summary>
/// <param name="Url">The tracker's authorize page.</param>
public sealed record ConnectStart(string Url);

/// <summary>Why a request was refused.</summary>
/// <param name="Message">The reason.</param>
public sealed record ConnectError(string Message);

/// <summary>
/// The pages: the Connect page, which signs in with the Web UI's stored API
/// key, and the callback the trackers send the browser to. The callback has
/// no Shoko sign-in (the tracker's redirect cannot carry one); the single-use
/// state value made by a signed-in Start binds it to a user, and the nonce
/// cookie set by that Start binds it to the browser.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("plugin/tracker-sync")]
public class ConnectPageController(ConnectService connect) : ControllerBase
{
    /// <summary>The Connect page.</summary>
    [HttpGet("connect")]
    public ContentResult ConnectPage()
    {
        NoStore(Response);
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'self'; base-uri 'none'; form-action 'none'";
        return Content(ConnectPages.ConnectHtml, "text/html; charset=utf-8");
    }

    /// <summary>The trackers' redirect target.</summary>
    [HttpGet("callback")]
    public async Task<ContentResult> Callback([FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? error, CancellationToken cancellationToken)
    {
        var result = await connect.CompleteAsync(state, code, error, tracker => Request.Cookies[ConnectService.NonceCookieName(tracker)], cancellationToken).ConfigureAwait(false);
        NoStore(Response);
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";
        var page = ConnectPages.Result(result);
        return new ContentResult { Content = page, ContentType = "text/html; charset=utf-8", StatusCode = result.Success ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest };
    }

    private static void NoStore(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";
    }
}

/// <summary>
/// The HTML of the two pages.
/// </summary>
internal static class ConnectPages
{
    private const string Style = """
        <style>
          :root { color-scheme: light dark; --bg: #f6f7f9; --fg: #1d2129; --muted: #5d6573; --card: #fff; --line: #d9dde3; --accent: #2b6cb0; --ok: #23824a; --bad: #b42318; }
          @media (prefers-color-scheme: dark) { :root { --bg: #16181d; --fg: #e6e8eb; --muted: #9aa3ae; --card: #1f2229; --line: #343944; --accent: #63a4ff; --ok: #4cc27a; --bad: #ff7b72; } }
          body { margin: 0; background: var(--bg); color: var(--fg); font: 15px/1.5 system-ui, sans-serif; }
          main { max-width: 640px; margin: 0 auto; padding: 24px 16px; }
          h1 { font-size: 1.4em; margin: 0 0 12px; }
          .card { background: var(--card); border: 1px solid var(--line); border-radius: 8px; padding: 16px; margin: 12px 0; }
          .muted { color: var(--muted); }
          .ok { color: var(--ok); } .bad { color: var(--bad); }
          button { font: inherit; padding: 6px 14px; border-radius: 6px; border: 1px solid var(--line); background: var(--card); color: var(--fg); cursor: pointer; margin-right: 8px; }
          button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
          button:disabled, a.button.waiting { opacity: 0.45; cursor: not-allowed; }
          a.button { display: inline-block; font: inherit; padding: 6px 14px; border-radius: 6px; border: 1px solid var(--line); text-decoration: none; margin-right: 8px; }
          a.button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
          .field { display: block; margin: 10px 0; }
          .field span { display: block; margin-bottom: 4px; }
          select { font: inherit; padding: 4px 8px; border-radius: 6px; border: 1px solid var(--line); background: var(--bg); color: var(--fg); }
          .field input { width: 100%; box-sizing: border-box; font: inherit; padding: 6px 8px; border-radius: 6px; border: 1px solid var(--line); background: var(--bg); color: var(--fg); }
          code { word-break: break-all; }
        </style>
        """;

    public const string ConnectHtml = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Connect trackers</title>
        """ + Style + """
        </head>
        <body>
        <main>
          <h1>Connect AniList and MyAnimeList</h1>
          <p id="who" class="muted">Loading…</p>
          <div id="trackers"></div>
          <div class="card" id="options" hidden></div>
          <div class="card" id="excluded" hidden></div>
          <div class="card" id="recent" hidden></div>
          <form class="card" id="clients" hidden>
            <details id="clientsDetails" open>
            <summary id="clientsSummary"><strong>API clients</strong></summary>
            <p class="muted">Each site needs an app of yours, made once. The plugin will use this redirect URL:</p>
            <p><code id="callbackAdmin"></code> <button type="button" id="copyCallback">Copy</button></p>
            <p class="muted">It must match the redirect URL in each tracker's app exactly, character for character: http or https, host, port and path.</p>
            <p class="muted">AniList: <a href="https://anilist.co/settings/developer" target="_blank" rel="noopener noreferrer">open AniList's developer page</a>, choose Create New Client, paste the redirect URL, then copy the ID and secret below.<br>
            MyAnimeList: <a href="https://myanimelist.net/apiconfig/create" target="_blank" rel="noopener noreferrer">open MyAnimeList's app form</a>, pick App Type "web", paste the redirect URL as the App Redirect URL, then copy the Client ID and Client Secret below.<br>
            A secret left empty keeps the saved one.</p>
            <label class="field"><span>AniList client ID</span><input id="anilistId" autocomplete="off"></label>
            <label class="field"><span>AniList client secret</span><input id="anilistSecret" type="password" autocomplete="new-password"></label>
            <label class="field"><span>MyAnimeList client ID</span><input id="malId" autocomplete="off"></label>
            <label class="field"><span>MyAnimeList client secret</span><input id="malSecret" type="password" autocomplete="new-password"></label>
            <label class="field"><span>Callback base address (the address you open Shoko on, e.g. https://shoko.example.com; empty uses the one shown greyed)</span><input id="callbackBase" autocomplete="off"></label>
            <button type="submit" class="primary">Save</button> <span id="clientsSaved" class="ok" hidden>Saved.</span>
            </details>
          </form>
          <div class="card muted" id="help" hidden>
            <p>Each tracker needs an API client whose redirect URL is exactly this, character for character:</p>
            <p><code id="callback"></code></p>
            <p>A Shoko admin enters each app's ID and secret on this page.</p>
          </div>
          <p id="error" class="bad" hidden></p>
        </main>
        <script>
        (function () {
          "use strict";
          var base = "../../api/plugin/tracker-sync/connect";
          function apiKey() {
            var q = new URLSearchParams(location.search).get("apikey");
            if (q) { try { history.replaceState(null, "", location.pathname); } catch (e) {} return q; }
            try { var s = JSON.parse(sessionStorage.getItem("state") || "{}"); if (s.apiSession && s.apiSession.apikey) return s.apiSession.apikey; } catch (e) {}
            try { var l = JSON.parse(localStorage.getItem("apiSession") || "{}"); if (l.apikey) return l.apikey; } catch (e) {}
            return null;
          }
          var key = apiKey();
          function el(tag, text, cls) { var e = document.createElement(tag); if (text) e.textContent = text; if (cls) e.className = cls; return e; }
          function fail(message) { var e = document.getElementById("error"); e.textContent = message; e.hidden = false; }
          function call(method, path) {
            return fetch(base + path, { method: method, headers: { "apikey": key, "Accept": "application/json" }, credentials: "same-origin" }).then(function (r) {
              if (r.status === 401 || r.status === 403) throw new Error("Shoko did not accept the sign-in. Open this page from Shoko's Web UI while signed in.");
              if (r.status === 204) return null;
              return r.json().then(function (body) { if (!r.ok) throw new Error(body && (body.Message || body.message) || ("HTTP " + r.status)); return body; });
            });
          }
          // The tracker's approve page is prepared before the click and opened by a
          // plain link: browsers (Safari above all) drop a window opened in a click
          // and only pointed somewhere after a request, and Shoko's Web UI shows this
          // page in a frame that may open new tabs but not leave the frame.
          function connectLink(id, label) {
            var a = el("a", label, "button primary waiting");
            a.target = "_blank"; a.rel = "noopener noreferrer";
            a.setAttribute("aria-disabled", "true");
            a.addEventListener("click", function (ev) { if (a.getAttribute("aria-disabled") === "true") ev.preventDefault(); });
            call("POST", "/" + id + "/start").then(function (body) {
              a.href = body.Url || body.url;
              a.removeAttribute("aria-disabled");
              a.className = "button primary";
            }).catch(function (e) { fail(e.message); });
            return a;
          }
          function save(id, body) {
            fetch(base + "/" + id + "/settings", { method: "PUT", headers: { "apikey": key, "Content-Type": "application/json" }, credentials: "same-origin", body: JSON.stringify(body) })
              .then(function (r) {
                if (r.ok) { load(); return; }
                return r.json().then(function (b) { throw new Error((b && (b.Message || b.message)) || ("Saving failed: HTTP " + r.status)); }, function () { throw new Error("Saving failed: HTTP " + r.status); });
              }).catch(function (e) { fail(e.message); });
          }
          function toggle(id, field, label, enabled, dryRun) {
            var p = el("p"); var l = el("label"); var c = el("input"); c.type = "checkbox";
            c.checked = field === "Enabled" ? enabled : dryRun;
            c.addEventListener("change", function () {
              save(id, { Enabled: field === "Enabled" ? c.checked : enabled, DryRun: field === "DryRun" ? c.checked : dryRun });
            });
            l.appendChild(c); l.appendChild(document.createTextNode(" " + label)); p.appendChild(l); return p;
          }
          function undoWindow(id, minutes, enabled, dryRun) {
            var p = el("p"); var l = el("label"); var s = document.createElement("select");
            [[0, "Off"], [5, "5 minutes"], [10, "10 minutes"], [30, "30 minutes"], [60, "60 minutes"]].forEach(function (o) {
              var opt = el("option", o[1]); opt.value = String(o[0]); if (o[0] === minutes) opt.selected = true; s.appendChild(opt);
            });
            s.addEventListener("change", function () { save(id, { Enabled: enabled, DryRun: dryRun, UndoWindowMinutes: parseInt(s.value, 10) }); });
            l.appendChild(document.createTextNode("Undo window: ")); l.appendChild(s); p.appendChild(l);
            p.appendChild(el("span", " Unwatching an episode this soon after its watch was sent undoes that change here.", "muted"));
            return p;
          }
          function liveLine(t, get) {
            var since = get("LiveSince");
            if (!get("Enabled")) return el("p", "Not live: sync is off, nothing is sent.", "muted");
            if (get("DryRun")) return el("p", "Not live: dry run is on, nothing is sent.", "muted");
            if (!since) return el("p", "Live: the start time is recorded with the next watch.", "muted");
            return el("p", "Live since " + new Date(since).toLocaleString().replace(/\.$/, "") + ". New watches sync on their own; use Sync my history for older ones.", "muted");
          }
          function send(method, path, body) {
            return fetch(base + path, { method: method, headers: { "apikey": key, "Content-Type": "application/json" }, credentials: "same-origin", body: JSON.stringify(body) })
              .then(function (r) {
                if (r.ok) { load(); return; }
                return r.json().then(function (b) { throw new Error((b && (b.Message || b.message)) || ("Saving failed: HTTP " + r.status)); }, function () { throw new Error("Saving failed: HTTP " + r.status); });
              }).catch(function (e) { fail(e.message); });
          }
          function pick(o, k) { return o[k] !== undefined ? o[k] : o[k.charAt(0).toLowerCase() + k.slice(1)]; }
          function exclude(id, on) { send("POST", "/exclusions", { AnidbID: id, Exclude: on }); }
          function renderOptions(o) {
            var card = document.getElementById("options"); card.textContent = ""; card.hidden = false;
            card.appendChild(el("h2", "Options (both trackers)"));
            [["SyncRewatches", "Sync rewatches: watching episode 1 of a completed anime again starts a rewatch"],
             ["ResumePausedDropped", "Resume paused/dropped shows when you watch more (off: their status is left alone)"],
             ["MakeNewEntriesPrivate", "Make new entries private (AniList only: MyAnimeList has no private flag)"]].forEach(function (f) {
              var p = el("p"); var l = el("label"); var c = el("input"); c.type = "checkbox"; c.checked = !!pick(o, f[0]);
              c.addEventListener("change", function () { var b = {}; b[f[0]] = c.checked; send("PUT", "/options", b); });
              l.appendChild(c); l.appendChild(document.createTextNode(" " + f[1])); p.appendChild(l); card.appendChild(p);
            });
          }
          function renderExcluded(list) {
            var card = document.getElementById("excluded"); card.textContent = ""; card.hidden = false;
            card.appendChild(el("h2", "Never sync these series"));
            if (!list.length) card.appendChild(el("p", "None. Add one from the recent syncs below, or by its AniDB ID.", "muted"));
            list.forEach(function (x) {
              var id = pick(x, "AnidbID"), name = pick(x, "Name");
              var p = el("p", (name ? name + " " : "") + "(AniDB " + id + ") ");
              var b = el("button", "Remove"); b.addEventListener("click", function () { exclude(id, false); }); p.appendChild(b); card.appendChild(p);
            });
            var form = el("p"); var input = el("input"); input.type = "number"; input.min = "1"; input.placeholder = "AniDB anime ID";
            var add = el("button", "Add"); add.addEventListener("click", function () { var v = parseInt(input.value, 10); if (v > 0) exclude(v, true); });
            form.appendChild(input); form.appendChild(document.createTextNode(" ")); form.appendChild(add); card.appendChild(form);
          }
          function renderRecent(rows) {
            var card = document.getElementById("recent"); card.textContent = ""; card.hidden = false;
            card.appendChild(el("h2", "Recent syncs"));
            if (!rows.length) { card.appendChild(el("p", "Nothing since Shoko started.", "muted")); return; }
            rows.forEach(function (r) {
              var id = pick(r, "AnidbID");
              var p = el("p", new Date(pick(r, "At")).toLocaleString() + " \u00B7 " + pick(r, "Tracker") + " \u00B7 " + pick(r, "Series") + " episode " + pick(r, "Episode") + ": " + pick(r, "Result") + " ");
              var b = el("button", "Never sync this series"); b.addEventListener("click", function () { exclude(id, true); }); p.appendChild(b); card.appendChild(p);
            });
          }
          // "Sync my history": a preview (nothing sent), then "Send N updates". Both run on the server; the page polls.
          var historyTimers = {};
          function hcall(method, id, path) { return call(method, "/" + id + "/history" + path); }
          function historyBlock(id, name, enabled, dryRun) {
            var box = el("div", null, "history");
            var refresh = function (r) { showHistory(box, id, name, enabled, dryRun, r); };
            refresh({ Phase: "none" });
            hcall("GET", id, "").then(refresh).catch(function () {});
            return box;
          }
          function watchHistory(box, id, name, enabled, dryRun) {
            clearTimeout(historyTimers[id]);
            historyTimers[id] = setTimeout(function () {
              hcall("GET", id, "").then(function (r) { showHistory(box, id, name, enabled, dryRun, r); }).catch(function (e) { fail(e.message); });
            }, 2000);
          }
          function showHistory(box, id, name, enabled, dryRun, r) {
            box.textContent = "";
            var phase = pick(r, "Phase") || "none";
            var running = phase === "previewing" || phase === "sending";
            var start = el("button", phase === "none" ? "Sync my history…" : "Preview again");
            start.disabled = running;
            start.addEventListener("click", function () {
              hcall("POST", id, "/preview").then(function (x) { showHistory(box, id, name, enabled, dryRun, x); }).catch(function (e) { fail(e.message); });
            });
            var p = el("p"); p.appendChild(start);
            if (phase === "none") p.appendChild(el("span", " Send what you watched in Shoko before going live. A preview comes first; nothing is sent until you press Send.", "muted"));
            box.appendChild(p);
            if (phase === "none") return;
            var n = function (k) { return pick(r, k) || 0; };
            var items = pick(r, "Items") || [];
            if (phase === "previewing") box.appendChild(el("p", "Reading your Shoko history and your " + name + " list…", "muted"));
            else if (phase === "sending") box.appendChild(el("p", "Sending… " + n("Sent") + " sent, " + n("ToSend") + " to go.", "muted"));
            else if (phase === "ready") box.appendChild(el("p", "Preview, nothing sent: " + n("ToSend") + " to send, " + n("SkippedAlreadySent") + " already sent by the plugin, " + n("SkippedTrackerAhead") + " already as far on " + name + ", " + n("NotSynced") + " not synced."));
            else box.appendChild(el("p", "Sent " + n("Sent") + ", skipped " + n("SkippedAlreadySent") + " already sent, skipped " + n("SkippedTrackerAhead") + " already as far on " + name + ", failed " + n("Failed") + (n("ToSend") ? ", " + n("ToSend") + " not sent yet" : "") + "."));
            if (pick(r, "Message")) box.appendChild(el("p", pick(r, "Message"), "bad"));
            var pending = n("ToSend") + n("Failed");
            if (!running && phase !== "previewing" && pending > 0) {
              var send = el("button", "Send " + pending + " update" + (pending === 1 ? "" : "s"), "primary");
              if (!enabled || dryRun) {
                send.disabled = true;
                box.appendChild(send);
                box.appendChild(el("span", " Dry run is on (or sync is off): turn it off above to send.", "muted"));
              } else {
                send.addEventListener("click", function () {
                  send.disabled = true;
                  hcall("POST", id, "/send").then(function (x) { showHistory(box, id, name, enabled, dryRun, x); }).catch(function (e) { fail(e.message); });
                });
                box.appendChild(send);
              }
            }
            function list(title, verdicts, open) {
              var rows = items.filter(function (i) { return verdicts.indexOf(pick(i, "Verdict")) >= 0; });
              if (!rows.length) return;
              var d = el("details"); d.open = open; d.appendChild(el("summary", title + " (" + rows.length + ")"));
              rows.forEach(function (i) {
                var what = [];
                if (pick(i, "Progress") != null) what.push("progress " + pick(i, "Progress"));
                if (pick(i, "Status")) what.push(pick(i, "Status"));
                if (pick(i, "StartedAt")) what.push("started " + pick(i, "StartedAt"));
                if (pick(i, "CompletedAt")) what.push("finished " + pick(i, "CompletedAt"));
                var line = pick(i, "Series") + (what.length ? ": " + what.join(", ") : "") + (pick(i, "Has") ? " (has " + pick(i, "Has") + ")" : "") + (pick(i, "Reason") ? ": " + pick(i, "Reason") : "");
                d.appendChild(el("p", line, "muted"));
              });
              box.appendChild(d);
            }
            list("To send", ["ToSend"], phase === "ready");
            list("Sent", ["Sent"], false);
            list("Failed", ["Failed"], true);
            list("Skipped: already sent by the plugin", ["AlreadySent"], false);
            list("Skipped: already as far on " + name, ["TrackerAhead"], false);
            list("Not synced", ["NotSynced"], false);
            if (running) watchHistory(box, id, name, enabled, dryRun);
          }
          function disconnect(id) { call("POST", "/" + id + "/disconnect").then(load).catch(function (e) { fail(e.message); }); }
          function render(status) {
            document.getElementById("who").textContent = "Signed in to Shoko as " + (status.Username || status.username) + ". The tokens are saved to this user only.";
            var callback = status.CallbackUrl || status.callbackUrl;
            var shown = callback || "unknown: set the callback base address below";
            document.getElementById("callback").textContent = shown;
            document.getElementById("callbackAdmin").textContent = callbackShown = shown;
            if (document.getElementById("callbackBase").value) previewCallback();
            var list = document.getElementById("trackers"); list.textContent = "";
            (status.Trackers || status.trackers || []).forEach(function (t) {
              var get = function (k) { return t[k] !== undefined ? t[k] : t[k.charAt(0).toLowerCase() + k.slice(1)]; };
              var card = el("div", null, "card");
              card.appendChild(el("h2", get("Name")));
              if (get("Connected")) {
                card.appendChild(el("p", "\u25CF Connected" + (get("AccountName") ? " as " + get("AccountName") : "") + ".", "ok"));
                card.appendChild(toggle(get("Tracker"), "Enabled", "Sync my watches to " + get("Name"), get("Enabled"), get("DryRun")));
                card.appendChild(toggle(get("Tracker"), "DryRun", "Dry run: only log what would be sent", get("Enabled"), get("DryRun")));
                card.appendChild(liveLine(t, get));
                card.appendChild(undoWindow(get("Tracker"), get("UndoWindowMinutes"), get("Enabled"), get("DryRun")));
                card.appendChild(historyBlock(get("Tracker"), get("Name"), get("Enabled"), get("DryRun")));
              } else {
                card.appendChild(el("p", "\u25CB Not connected. Press Connect, approve on " + get("Name") + " in the new tab, then come back here.", "muted"));
              }
              if (get("Status")) card.appendChild(el("p", get("Status"), "bad"));
              if (!get("ClientConfigured")) { card.appendChild(el("p", "The plugin has no client ID for this tracker yet.", "bad")); }
              if (get("ClientConfigured")) card.appendChild(connectLink(get("Tracker"), get("Connected") ? "Connect again" : "Connect " + get("Name")));
              if (get("Connected")) { var d = el("button", "Disconnect"); d.addEventListener("click", function () { disconnect(get("Tracker")); }); card.appendChild(d); }
              list.appendChild(card);
            });
            renderOptions(status.Options || status.options || {});
            renderExcluded(status.Excluded || status.excluded || []);
            renderRecent(status.Recent || status.recent || []);
          }
          var clientsShownOnce = false, callbackShown = "";
          // While the admin edits the base address, the redirect URL above shows what saving it would use.
          function previewCallback() {
            var cb = document.getElementById("callbackBase");
            var typed = (cb.value || cb.placeholder || "").trim().replace(/\/+$/, "");
            document.getElementById("callbackAdmin").textContent = typed ? typed + "/plugin/tracker-sync/callback" : callbackShown;
          }
          document.getElementById("callbackBase").addEventListener("input", previewCallback);
          function loadClients() {
            fetch(base + "/clients", { headers: { "apikey": key, "Accept": "application/json" }, credentials: "same-origin" }).then(function (r) {
              if (!r.ok) return null;
              return r.json();
            }).then(function (c) {
              if (!c) { document.getElementById("help").hidden = false; return; }
              var g = function (k) { return c[k] !== undefined ? c[k] : c[k.charAt(0).toLowerCase() + k.slice(1)]; };
              document.getElementById("anilistId").value = g("AnilistClientID") || "";
              document.getElementById("malId").value = g("MalClientID") || "";
              document.getElementById("anilistSecret").placeholder = g("AnilistSecretSet") ? "saved (leave empty to keep)" : "";
              document.getElementById("malSecret").placeholder = g("MalSecretSet") ? "saved (leave empty to keep)" : "";
              var cb = document.getElementById("callbackBase");
              cb.value = g("CallbackBaseUrl") || "";
              cb.placeholder = g("SuggestedCallbackBaseUrl") || "";
              document.getElementById("clients").hidden = false;
              previewCallback();
              var ready = g("AnilistClientID") && g("AnilistSecretSet") && g("MalClientID") && g("MalSecretSet");
              document.getElementById("clientsSummary").innerHTML = ready ? "<strong>API clients</strong> <span class=\"muted\">saved (click to edit)</span>" : "<strong>API clients</strong>";
              if (ready && !clientsShownOnce) document.getElementById("clientsDetails").open = false;
              clientsShownOnce = true;
            }).catch(function () { document.getElementById("help").hidden = false; });
          }
          document.getElementById("copyCallback").addEventListener("click", function () {
            var code = document.getElementById("callbackAdmin"), button = this;
            var done = function () { button.textContent = "Copied"; setTimeout(function () { button.textContent = "Copy"; }, 1500); };
            var select = function () { var r = document.createRange(); r.selectNodeContents(code); var sel = window.getSelection(); sel.removeAllRanges(); sel.addRange(r); button.textContent = "Press Ctrl/Cmd+C"; };
            try { navigator.clipboard.writeText(code.textContent).then(done, select); } catch (e) { select(); }
          });
          document.getElementById("clients").addEventListener("submit", function (ev) {
            ev.preventDefault();
            var cb = document.getElementById("callbackBase");
            var body = {
              AnilistClientID: document.getElementById("anilistId").value,
              AnilistClientSecret: document.getElementById("anilistSecret").value,
              MalClientID: document.getElementById("malId").value,
              MalClientSecret: document.getElementById("malSecret").value,
              CallbackBaseUrl: cb.value || cb.placeholder || ""
            };
            fetch(base + "/clients", { method: "PUT", headers: { "apikey": key, "Content-Type": "application/json" }, credentials: "same-origin", body: JSON.stringify(body) })
              .then(function (r) {
                if (r.ok) { document.getElementById("anilistSecret").value = ""; document.getElementById("malSecret").value = ""; document.getElementById("clientsSaved").hidden = false; document.getElementById("error").hidden = true; load(); loadClients(); return; }
                return r.json().then(function (b) { throw new Error((b && (b.Message || b.message)) || ("Saving failed: HTTP " + r.status)); }, function () { throw new Error("Saving failed: HTTP " + r.status); });
              }).catch(function (e) { fail(e.message); });
          });
          function load() { call("GET", "").then(render).catch(function (e) { document.getElementById("who").textContent = ""; fail(e.message); }); }
          if (!key) { document.getElementById("who").textContent = ""; fail("Open this page from Shoko's Web UI while signed in, in the same browser."); return; }
          window.addEventListener("focus", load);
          load();
          loadClients();
        })();
        </script>
        </body>
        </html>
        """;

    public static string Result(ConnectResult result)
    {
        var html = HtmlEncoder.Default;
        var title = result.Success ? "Connected" : "Not connected";
        var tracker = result.TrackerName is null ? string.Empty : $"<p class=\"muted\">{html.Encode(result.TrackerName)}</p>";
        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{title}}</title>
            {{Style}}
            </head>
            <body>
            <main>
              <h1 class="{{(result.Success ? "ok" : "bad")}}">{{title}}</h1>
              {{tracker}}
              <div class="card"><p>{{html.Encode(result.Message)}}</p></div>
              <p class="muted">{{(result.Success ? "You can close this tab. Dry run stays as it was (on by default): turn it off on the Connect page when Shoko's log shows the right updates." : "Close this tab and start again from the Connect page.")}}</p>
            </main>
            <script>try { history.replaceState(null, "", location.pathname); } catch (e) {}</script>
            </body>
            </html>
            """;
    }
}
