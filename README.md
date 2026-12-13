# Tracker Sync for Shoko

A Shoko Server 6 plugin that sends each Shoko user's watch progress to their
**AniList** and **MyAnimeList** lists. When a user watches an episode in a player that reports to Shoko
(such as Jellyfin through Shokofin), or marks it watched in the Web UI, the
plugin updates that anime's progress and status on each tracker the user has
connected.

It never lowers anything and never touches scores. Every user connects their
own accounts with a **Connect** button, and each tracker has its own on/off
switch and its own dry run, which starts **on**.

**Requires Shoko Server 6.0 or later.** Tested on Shoko Server 6.0.1.

> **Early release.** This plugin is new. It starts off and in dry run: once
> you turn a tracker's sync on, it only logs what it would send until you
> turn that tracker's dry run off. Check those dry-run lines in the Shoko log,
> and the Recent syncs list on the Connect page, before you do. Issues are
> welcome on [GitHub](https://github.com/zacaronii/shoko-plugin-tracker-sync/issues).

## Installing

### From Shoko's plugin repositories

1. In Shoko's Web UI, open **Settings → Plugin Management → Repositories**
   and add:

   ```
   https://raw.githubusercontent.com/zacaronii/shoko-plugin-tracker-sync/metadata/manifest.json
   ```

2. Browse the plugins, find **Tracker Sync** and install it. New releases are
   offered there as updates.
3. Restart Shoko. The log lists `Initialized plugin "Tracker Sync"`.

### By hand

1. Download `TrackerSync-v<version>-any.zip` from the
   [releases](https://github.com/zacaronii/shoko-plugin-tracker-sync/releases), or build the
   plugin (see [Building](#building)).
2. Stop Shoko.
3. Unzip the release, or copy the contents of `out/linux-x64/`, into Shoko's
   data folder under `plugins/TrackerSync/`. For the Docker image, this is
   `/home/shoko/.shoko/Shoko.CLI/plugins/TrackerSync/`.
4. Start Shoko. The log lists `Initialized plugin "Tracker Sync"`.

### Then

Register the two API clients, enter them on the Connect page, and connect,
as in [Setting it up](#setting-it-up). The plugin ships no API keys: each
install registers its own clients. Dry run stays on until you turn it off.

## What it sends

The same rules apply to both trackers.

- **Progress.** This is the run of watched regular episodes from episode 1
  with no gap. Watching 1, 2 and 4 gives progress 2. The episodes the
  tracker already counts count too, so a user at 5 on the tracker who
  watches 6 gets 6. Progress never goes past the tracker's episode count.
  Specials count only where the mapping file maps AniDB specials to an entry
  (an OVA, say); a special mapped further into an entry (episode 13 of 13)
  counts once the episodes before it do. Credits, trailers and other extras
  never count.
- **Status.**

  | Before | After | AniList | MyAnimeList |
  |---|---|---|---|
  | no entry, or plan to watch | first watch | CURRENT | watching |
  | paused or dropped | progress goes up | left alone (CURRENT with the option below) | left alone (watching with the option) |
  | watching | last episode reached | COMPLETED | completed |

  An anime still airing, or with no known episode count, stays watching.
- **Dates.** The start date is filled from Shoko's first watch, and the
  completion date from the last one, but only when the entry has none.
- **Never sent:**
  - lower progress, a lower rewatch count or a status going backwards (one
    check in front of every send guarantees it, whatever rule asked);
  - a date over one the entry already has;
  - scores, notes, tags, custom lists, hidden or private flags (except
    "Make new entries private" below, on an entry the plugin adds);
  - changes to a completed entry, unless rewatches are on;
  - unwatches (except the undo below), imports, and favourite, tag or rating
    changes;
  - anything watched before a tracker went live (below), unless you send it
    yourself with [Sync my history](#sync-my-history);
  - series on the user's never-sync list (below).
- **Rewatches** (off by default, one switch for both trackers). When this is
  on, watching episode 1 of a completed anime again starts a rewatch:
  REPEATING on AniList, "re-watching" (`is_rewatching`) on MyAnimeList.
  Rewatch progress is the gap-free run of episodes played again. Finishing
  it, with every episode watched, sets completed again and adds one to the
  rewatch count.

  A rewatch is a play of an episode the plugin saw watched before, whose
  play count went up since. Shoko's unwatch keeps the play count, so
  marking, unmarking and marking again is not a rewatch. The plugin keeps
  what it last saw of each episode in its state file; an episode it never
  saw (watched before 0.4.0 and never synced since) is not taken for a
  rewatch until it has seen it once.

  A rewatch is not counted when the completed entry was changed on the
  tracker after it, for example when you entered the rewatch on the site
  yourself while the tracker refused the server. Any change on the site
  counts for this, also a score.
- **Per-user options** (Connect page, both trackers):

  | Option | Default | |
  |---|---|---|
  | Sync rewatches | off | As above. |
  | Resume paused/dropped shows when you watch more | off | Off leaves a paused or dropped entry's status alone; progress still goes up. |
  | Make new entries private | off | AniList: an entry the plugin adds is private. MyAnimeList has no private flag. |
  | Never sync these series | empty | AniDB IDs whose watches (and undos) are never sent. Add one from the Recent syncs list or by ID. |

Marking a whole season watched sends one update per tracker, or one per
entry when the tracker splits the series over several. Events for a series
are gathered for 15 seconds first (this is configurable).

Watched means what Shoko's Web UI shows as watched: the episode has a last
played time. Shoko's unwatch clears that time but keeps the play count, so a
play count alone is not a watch.

## Going live never sends the past

Each tracker records when it went **live**: when dry run is turned off (or
sync turned on, or the tracker connected, with dry run already off). The
Connect page shows it as **Live since** with the date and time.

A watch from before that moment is never sent live. That includes a watch
still waiting its few seconds in the queue when you turn dry run off, and a
dry-run sync that failed and is retried later. The log says:

```
Skipped AniList for alice: Sousou no Frieren (AniDB 17617) episode 3 is from before live sync was turned on (watched …, live since …).
```

The watch time is when Shoko reported the watch, or the episode's last played
time when that is more than a minute older (an old watch reported again, for
example by a player). Progress itself still counts every watched episode: the
first live watch of a series sends the whole run, including episodes watched
before.

This is always on. Turning dry run back on, or sync off, clears the time, and
going live again records a new one. A tracker that was live before this
version, or was switched live through the API rather than the Connect page,
records the time at its next watch, and that watch is sent.

To send the past on purpose, once, use [Sync my history](#sync-my-history).

## Sync my history

For a user who left AniList or MyAnimeList alone for years: this sends what
they watched in Shoko before, once, when they ask. Each user does it for
their own account, one tracker at a time. Nothing happens on its own.

On the Connect page, press **Sync my history…** on a tracker.

1. **Preview.** The plugin reads your Shoko watch history and your whole
   list on the tracker (in one go, not anime by anime), and lists per anime
   what it would send: the progress, the status, and a start or completion
   date where the entry has none. This is a dry run: nothing is sent.
2. **Send N updates.** Sends the updates in the preview. Each entry is read
   again just before its update, and the update worked out again from that
   read, so a change made since the preview is never overwritten. The
   button stays off while the tracker's dry run is on.

The same rules as a live sync decide each update ([What it sends](#what-it-sends)),
with the same never-lower check. It also skips:

- **Anything the plugin already sent.** The state file keeps the furthest
  progress and status the plugin sent to each entry, live or by an earlier
  history sync. Also skipped: a series with a live sync waiting in the
  queue, and an entry whose change the plugin undid.
- **Anything the tracker already has.** The tracker's progress is already as
  high, or its status already as far along. A completed, dropped or
  rewatching entry is never changed, and dates alone are never sent.

It never lowers progress, never touches scores, and never starts a rewatch.
Series on the never-sync list are left out.

Requests go through each tracker's rate limit, shared with live syncs
(AniList 25 a minute by default, MyAnimeList 60), so a long history takes a
while: about two requests per update. The page shows how far it is.

If it stops partway (Shoko restarts, the tracker refuses the token), run it
again: preview, then send. Every update sent is written to the state file at
once, so nothing is sent twice. A failed update is listed with the reason;
pressing **Send** again tries it again.

When it is done, the page lists what was **sent**, **skipped (already
sent)**, **skipped (already as far on the tracker)**, and what **failed**,
each with the anime. The Shoko log has a line per update sent.

Installs that were live before 0.5.0 have no record of what was sent live
then. Those entries show as "already as far on the tracker", since the
tracker has them.

## An unwatch soon after a sent watch undoes it

If you unwatch an episode in Shoko soon after the plugin sent the change its
watch caused, the plugin undoes that change on that tracker:

- if the plugin created the list entry, the entry is **deleted** (AniList
  `DeleteMediaListEntry`, MyAnimeList `DELETE /v2/anime/{id}/my_list_status`);
- otherwise the entry's **status, progress, rewatch count and dates are put
  back** to what they were just before the change. A date that was empty is
  cleared again.

"Soon" is the **undo window**, set per tracker on the Connect page: Off, 5,
10 (the default), 30 or 60 minutes, counted from when the change was sent.

How it decides:

- Each sent change remembers the entry as it was before, and which episodes
  it carried: the watched episode, and every episode its progress step
  covered (marking 1 to 3 at once is one change that carries all three).
- Unwatching an episode undoes the latest change that carried it. Watch 1,
  then 2, then unwatch 2: the entry goes back to progress 1. Unwatch 1 as well
  and the entry the plugin created is deleted. Unwatching 1 while 2 is still
  watched also undoes the change for 2, since it was built on the first one.
- When one change carried several episodes, the ones before the unwatched
  episode stay. Mark 1 to 3, then unwatch 3: the entry goes to progress 2
  and is neither deleted nor put back to before. A change that started a
  rewatch is the exception: it is taken back as a whole, so the entry is
  completed again.
- The undo only happens when the entry still shows what the plugin last set
  (status, progress, rewatch count and dates). If you changed it on the site
  in the meantime, it is left alone and logged. An entry the plugin added is
  also kept when you gave it a score, notes, tags or comments.
- An episode watched again before the undo ran is not undone.
- Outside the window, or with the window off, an unwatch changes nothing, as
  before, and the log says why. In dry run, the log says what would be undone.
- This is the only time the plugin lowers progress, and never below the
  recorded state.
- An undo sticks: the plugin does not send the undone change again (a player
  reporting the episode again, a retry) until an episode of that series is
  watched or unwatched in Shoko.
- The sent changes are kept in memory for three hours. A Shoko restart
  forgets them, so an unwatch after a restart changes nothing.

## What survives a restart

The plugin keeps a small state file, `tracker-sync-state.json`, in its data
folder: the jobs still waiting, being sent or waiting for a retry (so a
restart does not drop a watch), what it last saw of each episode (for rewatches), the undos
that stick, the rewatches counted, and the furthest progress and status it
sent to each entry (so Sync my history never sends anything twice). It is written through a temporary file that replaces it.
A state file the plugin cannot read is tried again for two seconds, then kept
next to the new one as `tracker-sync-state.json.unreadable-<time>`, and the
log says so.

## Finding the entry

Both trackers use the
[anibridge-mappings](https://github.com/anibridge/anibridge-mappings) file.
It maps AniDB episode ranges to AniList and MyAnimeList entries, including
split cours (for example AniDB 13- = the second entry's 1-) and offsets. The
file is downloaded once a day into the plugin's cache folder. If a download
fails (or stalls for a minute), the plugin keeps using the copy it already
has; a damaged copy is downloaded again.

- **AniList** first uses Shoko's own AniList links, when the AniList metadata
  plugin has linked the series. If the mapping file has episode ranges for
  the linked ID, those ranges are used. A single linked entry the file does
  not know is used in place of the file's first entry for the series, but
  never for episodes past that one: those wait until the file has them, so a
  new season is not marked finished by an episode number that counts on.
  Without links it uses the mapping file.
- **MyAnimeList** uses the mapping file's `mal:` entries. When the mapping
  file has no entry for the watched episode (common for a newly airing
  season), it falls back to the MAL ID that Shoko stores with the linked
  AniList entry (its cross-source IDs, as of the last AniList refresh), with
  the same limit. A
  series the mapping file covers syncs exactly as before.

Only the entries that contain a watched episode of the sync are updated. When Shoko
links only the first cour, an episode of the second is found through the
mapping file. A series with no mapping is logged and skipped, and tried
again every 6 hours for 30 days (only for the tracker that missed), so it
syncs by itself once the daily mapping file has the entry; the tries that
still find nothing are not listed again in Recent syncs. If no mapping file
could be had at all yet, the sync is retried, not skipped.

The mapping file's v3 ranges are honoured: `x`, `x-y` and open `x-` ranges,
target ranges with gaps (`1-6,8-13`: source 7 is target 8), and the `|n`
ratio (one source episode is `n` target episodes; `|-n`, `n` source episodes
are one target episode). A range whose two sides do not hold the same
number of episodes is skipped, never guessed at.

## Setting it up

### 1. The callback address

Both trackers send the browser back to one address on your Shoko server:

```
https://shoko.example.com/plugin/tracker-sync/callback
http://192.168.1.10:8111/plugin/tracker-sync/callback
```

It is the address you open Shoko on, followed by
`/plugin/tracker-sync/callback`. Each tracker compares it character for
character, so `http` and `https`, the host, the port and the spelling must
all be the same everywhere. The Connect page (step 4) shows the exact address
the plugin will send, under **API clients**.

Until you set **Callback base address**, the plugin works it out from the
page you opened:

- **Behind a reverse proxy** (nearly every install), Shoko itself sees plain
  http. The plugin reads the proxy's `X-Forwarded-Proto` and
  `X-Forwarded-Host` headers, or the standard `Forwarded` header, so
  `https://shoko.example.com` gives an https callback. Most proxies (Traefik,
  Caddy, nginx Proxy Manager, SWAG) send these by default.
- **Without those headers**, a public host name or IP is taken to be https.
  Only `localhost`, `127.x`, `::1`, LAN addresses (`10.x`, `172.16-31.x`,
  `192.168.x`, Tailscale's `100.64-127.x`, IPv6 local) and LAN-only names
  (no dot, `.local`, `.lan`, `.home.arpa`, `.internal`) keep http.

If the address shown is wrong, set **Callback base address** in the API
clients box. A saved address is always used as it is and never replaced.

If you open Shoko on more than one address, pick one, register it, and enter
it as **Callback base address** in the plugin's settings (for example
`http://192.168.1.10:8111`). The plugin then always sends that address.
Press Connect from a page opened on that same address: Connect is bound to
the browser by a cookie, which only reaches the callback on the same host,
so the Connect page refuses (and says where to go) on another one.

### 2. Register an AniList API client

1. Open <https://anilist.co/settings/developer> and choose
   **Create New Client**.
2. Enter any name, and set **Redirect URL** to the callback address from
   step 1.
3. Save, then note the client's **ID** and **Secret**.

AniList tokens last one year and cannot be refreshed. When one runs out,
press Connect again. To revoke access sooner, remove the client under
AniList's **Settings → Apps**.

### 3. Register a MyAnimeList API client

1. Open <https://myanimelist.net/apiconfig> and choose **Create ID**.
2. Set **App Type** to **web**, so the client gets a secret.
3. Set **App Redirect URL** to the callback address from step 1. Fill in the
   other required fields (name, description, homepage) with anything
   sensible, and choose non-commercial.
4. Save, then note the **Client ID** and **Client Secret**.

MyAnimeList access tokens last about a month. The plugin refreshes every
connected user's tokens about once a day in the background (and before a
sync when they are close to running out), so you connect once.

**If a site will not save a plain `http://` LAN address.** MyAnimeList
accepts `http://localhost` redirect addresses. AniList documents no rule
either way. If one refuses your address, there are two ways round it:

- Register `http://localhost:8111/plugin/tracker-sync/callback` and set
  **Callback base address** to `http://localhost:8111`. Then press Connect
  from a browser that reaches Shoko as `localhost:8111`: on the Shoko machine
  itself, or through an SSH tunnel (`ssh -L 8111:SHOKO-ADDRESS:8111 …`). You
  only need the tunnel for the moment of connecting.
- For AniList only, the manual token still works: register the redirect URL
  `https://anilist.co/api/v2/oauth/pin`, open
  `https://anilist.co/api/v2/oauth/authorize?client_id=YOUR_ID&response_type=token`,
  and paste the token into **AniList access token** (step 5).

### 4. Enter the clients, then connect

Open the **Connect page**. The Web UI lists it under **Plugins** in the
settings sidebar as **Connect AniList and MyAnimeList**, or open it directly:

```
https://YOUR-SHOKO-ADDRESS/plugin/tracker-sync/connect
```

1. As a Shoko admin, fill in the **API clients** box: the AniList client ID
   and secret, the MyAnimeList client ID and secret, and the **Callback base
   address** (left empty, it shows greyed the address worked out above, and
   saving keeps that one). The redirect URL above the fields shows what will
   be sent as you type. The box links to both sites' app pages and has a **Copy** button
   for the redirect URL. Save. The secrets are never shown again; leaving a
   secret empty later keeps the saved one.
2. Press **Connect** on AniList. Its authorize page opens in a new tab.
   Approve it, and the tab shows **Connected as YOUR-ANILIST-NAME**.
3. Press **Connect** on MyAnimeList and do the same.

Shoko 6's Web UI has no settings page for a plugin's configuration, which is
why the clients are entered here. Other Shoko users see the same page without
the API clients box, and connect their own accounts; the tokens are always
saved to the user who pressed Connect.

The Web UI also lists it as a plugin page. Open it while signed in to the Web
UI, in the same browser, and it signs in with the Web UI's stored session.
It shows each tracker as connected or not, with **Connect**, **Disconnect**,
the two switches below, the **Live since** time and the **Undo window**. The tokens are always saved to the user who
pressed Connect.

### 5. Each user's settings

Each Shoko user has these settings. The Connect page sets the tokens and the
switches.

| Setting | Default | |
|---|---|---|
| AniList: enabled | off | Send this user's watches to AniList. Connecting turns it on. |
| AniList: dry run | **on** | Read AniList and log the update it would send, without sending it. |
| AniList access token | | Set by Connect, or pasted by hand. Masked. |
| MyAnimeList: enabled | off | Send this user's watches to MyAnimeList. Connecting turns it on. |
| MyAnimeList: dry run | **on** | The same, for MyAnimeList. |
| MyAnimeList access and refresh tokens, expiry | | Set by Connect and kept fresh by the plugin. The tokens are masked. |
| AniList status, MyAnimeList status | | "Reconnect needed" and why, when the plugin disconnected a tracker. |
| Sync rewatches | off | For both trackers, as above. |
| Resume paused/dropped shows when you watch more | off | For both trackers. |
| Make new entries private | off | AniList only. |
| Never sync these series (AniDB IDs) | empty | For both trackers. |
| AniList: live since, MyAnimeList: live since | | Set by the plugin when the tracker goes live; read-only. |
| AniList: undo window, MyAnimeList: undo window | 10 minutes | Off, 5, 10, 30 or 60 minutes on the Connect page. |

They are kept in the user's own user configuration, with ID `tracker-sync`.
Shoko's Web UI has no page for user configurations yet, so use the Connect
page, or the API:

```sh
curl -X PUT "http://SHOKO:8111/api/v3/User/Current/Configuration/tracker-sync" \
  -H "apikey: USER_API_KEY" -H "Content-Type: application/json" \
  -d '{"Enabled": true, "DryRun": true, "MalEnabled": true, "MalDryRun": true, "SyncRewatches": false, "UndoWindowMinutes": 10, "MalUndoWindowMinutes": 10}'
```

The plugin's settings also have an AniList-only **Accounts** list, keyed by
Shoko username, for AniList tokens pasted by hand. A user's own configuration
wins when it holds an AniList token.

Leave dry run on at first. The Shoko log then shows lines like these:

```
Dry run for alice: would send AniList update (mediaId=154587, status=CURRENT, progress=3) for Sousou no Frieren (AniDB 17617); it has PLANNING at 0/28.
Dry run for alice: would send MyAnimeList update (mediaId=52991, status=CURRENT, progress=3) for Sousou no Frieren (AniDB 17617); it has PLANNING at 0/28.
```

When they look right, turn dry run off for that tracker on the Connect page.

### Plugin settings

| Setting | Default |
|---|---|
| Mappings URL | `…/anibridge-mappings/releases/download/v3/mappings.min.json` (plain JSON) |
| Refresh mappings after (hours) | 24 |
| Use Shoko's AniList links | on |
| AniList requests per minute | 25 (at most 30) |
| MyAnimeList requests per minute | 60 |
| Wait before syncing (seconds) | 15 |
| Connect: AniList client ID and secret, MyAnimeList client ID and secret | |
| Connect: Callback base address | empty: the address Shoko was opened on |

## How Connect works

Both trackers use OAuth's authorization code grant. The tracker sends the
code back as a query parameter, so the callback is a plain server request: no
token passes through the page's JavaScript or the address bar.

1. **Start.** The Connect page's `start` call needs the user to be signed in
   to Shoko. The plugin makes a random **state** value. It is bound to that
   Shoko user and that tracker, usable once, and only for 10 minutes. It is
   also bound to the browser: the call sets a random nonce in an HttpOnly,
   SameSite=Lax cookie (Secure on https), and the callback must bring the
   same nonce back, so an authorize link started by someone else and opened
   in your browser is refused. The settings page's Connect buttons open the
   Connect page. For MyAnimeList the plugin also makes a PKCE
   verifier. MyAnimeList only supports the `plain` method, so the challenge
   is the verifier itself. The plugin then sends the browser to the
   tracker's authorize page.
2. **Callback.** The tracker sends the browser to `/plugin/tracker-sync/callback`
   with the code and the state. This page needs no Shoko sign-in, because
   the tracker's redirect cannot carry one. The state value binds it to a
   user, the nonce cookie to the browser (the redirect is a top-level
   navigation, so a SameSite=Lax cookie comes along). A missing, unknown,
   used or expired state, or a missing or different nonce, is refused before
   anything is exchanged.
3. **Exchange.** The plugin exchanges the code for tokens, using the
   client secret and, for MyAnimeList, the verifier. It reads the account
   name with a read-only request: AniList's `Viewer`, MyAnimeList's
   `users/@me`. It saves the tokens to the user who started.
4. The page shows **Connected as NAME**. Tokens are never logged, and never
   sent back to the browser or by any API.

| Route | Sign-in | |
|---|---|---|
| `GET /plugin/tracker-sync/connect` | the page signs in itself | The Connect page. |
| `GET /plugin/tracker-sync/callback` | none: bound by the state value | The trackers' redirect target. |
| `GET /api/plugin/tracker-sync/connect` | Shoko API key | The user's connections, options, never-sync list, recent syncs and the callback address. No tokens. |
| `POST /api/plugin/tracker-sync/connect/{anilist\|mal}/start` | Shoko API key | Returns the authorize page address. |
| `POST /api/plugin/tracker-sync/connect/{anilist\|mal}/disconnect` | Shoko API key | Removes the user's tokens and turns the tracker off. |
| `PUT /api/plugin/tracker-sync/connect/{anilist\|mal}/settings` | Shoko API key | `{"Enabled": …, "DryRun": …}` for the user. |
| `PUT /api/plugin/tracker-sync/connect/options` | Shoko API key | `{"SyncRewatches": …, "ResumePausedDropped": …, "MakeNewEntriesPrivate": …}`; a missing value is kept. |
| `POST /api/plugin/tracker-sync/connect/exclusions` | Shoko API key | `{"AnidbID": 12345, "Exclude": true}` adds to the never-sync list, `false` takes off. |
| `GET`/`PUT /api/plugin/tracker-sync/connect/clients` | Shoko API key, admin | The API clients (never the secrets). 403 for other users. |
| `POST /api/plugin/tracker-sync/connect/{anilist\|mal}/history/preview` | Shoko API key | Starts a Sync my history preview. Sends nothing. |
| `POST /api/plugin/tracker-sync/connect/{anilist\|mal}/history/send` | Shoko API key | Sends the last preview's updates. Refused while dry run is on. |
| `GET /api/plugin/tracker-sync/connect/{anilist\|mal}/history` | Shoko API key | Where it is: the phase, the counts and one line per anime. |

An admin can add `?userID=N` to the three history routes to preview or send
for another Shoko user, with that user's own tokens and settings. Other users
get 403.

## Rate limits and failures

- **Rate limits.** Each tracker has one limit, shared by all users.
  AniList's is 25 requests a minute by default and at most 30 (AniList's own
  limit is often lowered to 30). MyAnimeList's is 60 a minute, about one a
  second. MyAnimeList does not document its limits, so the plugin keeps to
  that.
- **429.** The plugin waits for the time the Retry-After header gives (in
  seconds or as a date). When AniList says `X-RateLimit-Remaining: 0`, every
  request waits until its `X-RateLimit-Reset`.
- **Server and network errors**, and answers that are not the tracker's own
  (a firewall's 403, a maintenance page). These are retried, then that
  tracker's sync is queued again after 5, 10, 20 minutes and so on, up to 3
  hours apart, for 7 days after the watch. Each waiting series has its own
  waits, and in one round a tracker that does not answer is asked for one of
  them only; so with many series waiting it can be asked every 5 minutes or so.
  The other tracker is not asked again. Recent syncs lists the first failure and how it ended. An episode
  watched meanwhile joins the ones waiting. An undo is tried again for 2
  hours.
- **Refused token.**
  - On AniList, the token is cleared and the Connect page shows "Reconnect
    needed". Connect again.
  - On MyAnimeList, the plugin refreshes the token once and tries again.
- **Failed MyAnimeList refresh.** Only when MyAnimeList says the refresh
  token itself is expired or revoked does the plugin clear the tokens and set
  **MyAnimeList status** to say why. It logs this once and stops asking
  MyAnimeList until the user connects again. A refresh that fails any other
  way keeps the tokens and is retried with the sync: a server or network
  error, a firewall's or maintenance page, or a refused API client (a mistyped
  secret), which the status on the Connect page then tells an admin to fix.
- Nothing is ever thrown back into Shoko.

## Building

The plugin needs the .NET 10 SDK. `dotnet.sh` runs it in Docker
(`mcr.microsoft.com/dotnet/sdk:10.0`) as the current user.

```sh
./dotnet.sh build Shoko.Plugin.TrackerSync.slnx -c Release
./dotnet.sh test tests/Shoko.Plugin.TrackerSync.Tests
./dotnet.sh publish source/Shoko.Plugin.TrackerSync -c Release -r linux-x64 --self-contained false -o out/linux-x64
```

If Docker runs on a host that sees this folder at another path, set
`HOST_ROOT` (this folder) and `HOST_NUGET` (a NuGet cache folder) to their
host paths.

The tests never contact AniList or MyAnimeList. Fake HTTP handlers stand in
for both, including their token endpoints.

## Releasing

Pushing a tag `v<version>` runs `.github/workflows/release.yml`. It checks
that the tag matches `<Version>` in `Directory.Build.props` and is on `main`,
builds and tests, packs the plugin with `shoko-build` (pinned in
`.config/dotnet-tools.json`), creates the GitHub release with the zip, and
writes the release entry (download URL, sha256 checksum, sizes) into
`manifest.json` on the `metadata` branch, the repository URL above. The
`manifest.json` on `main` is only a stub; the workflow never commits to
`main`. The release notes are the annotated tag's message, else the version's section of `CHANGELOG.md`.

```sh
git tag -a v1.2.3 -m "What changed"   # after bumping <Version> and merging
git push origin v1.2.3
```

The `metadata` branch is seeded once by hand, with the plugin's identity
and no releases; the workflow stops before building if it is missing.

To try the packaging without publishing anything (.NET 10 SDK):

```sh
dotnet tool restore
mkdir -p out/proof && cp manifest.json out/proof/
cd source/Shoko.Plugin.TrackerSync
dotnet shoko-build -c Release --channel Stable \
  --tag "v$(dotnet msbuild -getProperty:Version -nologo)" \
  --manifest ../../out/proof/manifest.json \
  --output '../../out/proof/TrackerSync-{tag}-{runtime}.zip' \
  --url 'https://example.invalid/{tag}/TrackerSync-{tag}-{runtime}.zip'
```

## License

GPL-3.0-only. See [COPYING](COPYING).
