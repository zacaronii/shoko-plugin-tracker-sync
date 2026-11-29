# Tracker Sync for Shoko

A Shoko Server 6 plugin that sends each Shoko user's watch progress to their
**AniList** and **MyAnimeList** lists. When a user watches an episode (in the
Web UI, or in a player that reports to Shoko, such as Jellyfin through
Shokofin), the plugin updates that anime's progress and status on each
tracker the user has connected.

It never lowers progress and never touches scores. Every user connects their
own accounts with a **Connect** button, and each tracker has its own on/off
switch and its own dry run, which starts **on**.

## What it sends

The same rules apply to both trackers.

- **Progress.** This is the run of watched regular episodes from episode 1
  with no gap. Watching 1, 2 and 4 gives progress 2. Specials, credits,
  trailers and other extras never count.
- **Status.**

  | Before | After | AniList | MyAnimeList |
  |---|---|---|---|
  | no entry, or plan to watch | first watch | CURRENT | watching |
  | paused or dropped | progress goes up | CURRENT | watching |
  | any | last episode reached | COMPLETED | completed |

  An anime with no known episode count (still airing) stays watching.
- **Dates.** The start date is filled from Shoko's first watch, and the
  completion date from the last one, but only when the entry has none.
- **Never sent:**
  - lower progress;
  - scores, notes, tags or private flags;
  - changes to a completed entry, unless rewatches are on;
  - unwatches (except the undo below), imports, and favourite, tag or rating
    changes;
  - anything watched before a tracker went live (below).
- **Rewatches** (off by default, one switch for both trackers). When this is
  on, watching episode 1 of a completed anime again starts a rewatch:
  REPEATING on AniList, "re-watching" (`is_rewatching`) on MyAnimeList.
  Finishing it sets completed again and adds one to the rewatch count.

Marking a whole season watched sends one update per tracker. Events for a
series are gathered for 15 seconds first (this is configurable).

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

## An unwatch soon after a sent watch undoes it

If you unwatch an episode in Shoko soon after the plugin sent the change its
watch caused, the plugin undoes that change on that tracker:

- if the plugin created the list entry, the entry is **deleted** (AniList
  `DeleteMediaListEntry`, MyAnimeList `DELETE /v2/anime/{id}/my_list_status`);
- otherwise the entry's **status, progress and rewatch count are put back**
  to what they were just before the change. Dates the change filled in stay.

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
- The undo only happens when the entry still shows what the plugin last set.
  If you changed it on the site in the meantime, it is left alone and logged.
- Outside the window, or with the window off, an unwatch changes nothing, as
  before, and the log says why. In dry run, the log says what would be undone.
- This is the only time the plugin lowers progress, and only back to the
  recorded state.
- The sent changes are kept in memory for three hours. A Shoko restart
  forgets them, so an unwatch after a restart changes nothing.

## Finding the entry

Both trackers use the
[anibridge-mappings](https://github.com/anibridge/anibridge-mappings) file.
It maps AniDB episode ranges to AniList and MyAnimeList entries, including
split cours (for example AniDB 13- = the second entry's 1-) and offsets. The
file is downloaded once a day into the plugin's cache folder. If a download
fails, the plugin keeps using the copy it already has.

- **AniList** first uses Shoko's own AniList links, when the AniList metadata
  plugin has linked the series. If the mapping file has episode ranges for
  the linked ID, those ranges are used. Otherwise it uses the mapping file.
- **MyAnimeList** uses the mapping file's `mal:` entries. Shoko has no
  MyAnimeList links.

Only the entry that contains the watched episode is updated. A series with
no mapping is logged and skipped.

## Setting it up

### 1. The callback address

Both trackers send the browser back to one address on your Shoko server:

```
http://SHOKO-ADDRESS:8111/plugin/tracker-sync/callback
```

`SHOKO-ADDRESS` is the address you open Shoko on, for example a LAN IP or a
Tailscale name. Each tracker compares this address character for character,
so use the same host, port and spelling everywhere. The Connect page (step 4)
shows the exact address Shoko will send.

If you open Shoko on more than one address, pick one, register it, and enter
it as **Callback base address** in the plugin's settings (for example
`http://192.168.1.10:8111`). The plugin then always sends that address,
whichever one you opened Shoko on.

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

MyAnimeList access tokens last about a month. The plugin refreshes them two
days before they run out, so you connect once.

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
   address** (prefilled with the address you opened Shoko on, when that is
   https). The box links to both sites' app pages and has a **Copy** button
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
| MyAnimeList status | | Why the plugin disconnected MyAnimeList, if it did. |
| Sync rewatches | off | For both trackers, as above. |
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
| AniList requests per minute | 30 |
| MyAnimeList requests per minute | 60 |
| Wait before syncing (seconds) | 15 |
| Connect: AniList client ID and secret, MyAnimeList client ID and secret | |
| Connect: Callback base address | empty: the address Shoko was opened on |

## How Connect works

Both trackers use OAuth's authorization code grant. The tracker sends the
code back as a query parameter, so the callback is a plain server request: no
token passes through the page's JavaScript or the address bar.

1. **Start.** The Connect button, or the Connect page's `start` call, needs
   the user to be signed in to Shoko. The plugin makes a random **state**
   value. It is bound to that Shoko user and that tracker, usable once, and
   only for 10 minutes. For MyAnimeList the plugin also makes a PKCE
   verifier. MyAnimeList only supports the `plain` method, so the challenge
   is the verifier itself. The plugin then sends the browser to the
   tracker's authorize page.
2. **Callback.** The tracker sends the browser to `/plugin/tracker-sync/callback`
   with the code and the state. This page needs no Shoko sign-in, because
   the tracker's redirect cannot carry one. The state value binds it to a
   user. A missing, unknown, used or expired state is refused before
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
| `GET /api/plugin/tracker-sync/connect` | Shoko API key | The user's connections and the callback address. No tokens. |
| `POST /api/plugin/tracker-sync/connect/{anilist\|mal}/start` | Shoko API key | Returns the authorize page address. |
| `POST /api/plugin/tracker-sync/connect/{anilist\|mal}/disconnect` | Shoko API key | Removes the user's tokens and turns the tracker off. |
| `PUT /api/plugin/tracker-sync/connect/{anilist\|mal}/settings` | Shoko API key | `{"Enabled": …, "DryRun": …}` for the user. |

## Rate limits and failures

- **Rate limits.** Each tracker has one limit, shared by all users.
  AniList's is 30 requests a minute by default; AniList allows about 90.
  MyAnimeList's is 60 a minute, about one a second. MyAnimeList does not
  document its limits, so the plugin keeps to that.
- **429.** The plugin waits for the time the Retry-After header gives.
- **Server and network errors.** These are retried, then that tracker's sync
  is queued again after 5 and then 10 minutes. The other tracker is not
  asked again.
- **Refused token.**
  - On AniList, the failure is logged and not retried. Connect again.
  - On MyAnimeList, the plugin refreshes the token once and tries again.
- **Failed MyAnimeList refresh.** If MyAnimeList refuses the refresh token,
  the plugin clears the tokens and sets **MyAnimeList status** to say why.
  It logs this once and stops asking MyAnimeList until the user connects
  again. A refresh that fails for a passing reason, such as a server or
  network error, keeps the tokens and is retried with the sync.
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

## Installing

1. Stop Shoko.
2. Copy the contents of `out/linux-x64/` into Shoko's data folder, under
   `plugins/TrackerSync/`. For the Docker image, this is
   `/home/shoko/.shoko/Shoko.CLI/plugins/TrackerSync/`.
3. Start Shoko. The log lists `Initialized plugin "Tracker Sync"`.
4. Register the two API clients, enter them in the plugin's settings, and
   connect, as above. Dry run stays on until you turn it off.

## License

GPL-3.0-only. See [COPYING](COPYING).
