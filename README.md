# AniList Sync for Shoko

A Shoko Server 6 plugin that sends each Shoko user's watch progress to their
AniList list. When a user watches an episode (in the Web UI, or in a player
that reports to Shoko, such as Jellyfin through Shokofin), the plugin sets
that anime's progress on AniList, and its status to CURRENT or COMPLETED.

It never lowers progress and never touches scores.

## What it sends

- **Progress.** This is the run of watched regular episodes from episode 1
  with no gap. Watching 1, 2 and 4 gives progress 2. Specials, credits,
  trailers and other extras never count.
- **Status.**
  - With no entry, or PLANNING, the first watch sets CURRENT.
  - PAUSED or DROPPED become CURRENT when progress goes up.
  - Reaching AniList's episode count sets COMPLETED.
  - An anime with no known episode count (still airing) stays CURRENT.
- **Dates.** The start date is filled from Shoko's first watch, and the
  completion date from the last one, but only when the entry has none.
- **Never sent:**
  - lower progress;
  - scores, notes or private flags;
  - changes to a COMPLETED entry, unless rewatches are on;
  - unwatches, imports, and favourite, tag or rating changes.
- **Rewatches** (off by default). When this is on, watching episode 1 of a
  COMPLETED anime again sets REPEATING. Finishing it sets COMPLETED and adds
  one to the rewatch count.

Marking a whole season watched sends a single update. Events for a series
are gathered for 15 seconds first (this is configurable).

## Finding the AniList entry

1. **Shoko's own AniList links.** These are used when the AniList metadata
   plugin has linked the series. If the mapping file has episode ranges for
   the linked ID, those ranges are used.
2. **The anibridge-mappings file.** If there is no Shoko link, the plugin
   uses the
   [anibridge-mappings](https://github.com/anibridge/anibridge-mappings) file.
   It maps AniDB to AniList episode ranges, including split cours (for
   example AniDB 13- = the second AniList entry's 1-) and offsets. It is
   downloaded once a day into the plugin's cache folder. If a download fails,
   the plugin keeps using the copy it already has.

Only the AniList entry that contains the watched episode is updated. A series
with no mapping is logged and skipped.

## Rate limits and failures

- **Rate limit.** All users share one limit: 30 requests a minute by default.
  AniList allows about 90.
- **429.** The plugin waits for the time AniList's Retry-After header gives.
- **Server and network errors.** These are retried, then the whole sync is
  queued again after 5 and then 10 minutes.
- **Refused token.** This is logged and not retried.
- Nothing is ever thrown back into Shoko.

## Setting it up

### 1. Get an AniList access token

1. Open <https://anilist.co/settings/developer> and choose
   **Create New Client**.
2. Enter any name, and set the redirect URL to
   `https://anilist.co/api/v2/oauth/pin`.
3. Note the client's **ID**.
4. While logged in to AniList, open:

   ```
   https://anilist.co/api/v2/oauth/authorize?client_id=YOUR_CLIENT_ID&response_type=token
   ```

5. Approve the request. AniList shows a long token: copy it.

The token lasts one year. To stop it working sooner, revoke the client under
AniList's **Settings → Apps**.

### 2. Give the token to Shoko

Each Shoko user has these settings:

| Setting | Default | |
|---|---|---|
| Enabled | off | Send this user's watches. |
| Dry run | **on** | Read AniList and log the update it would send, without sending it. |
| AniList access token | | The token from step 1. Shoko masks it whenever it leaves the server. |
| Sync rewatches | off | REPEATING and the rewatch count, as above. |

Save them in either place:

- **The user's own user configuration**, with ID `anilist-sync`. At the
  moment Shoko's Web UI has no page for user configurations, so use the API.
  For example, with the user's own API key:

  ```sh
  curl -X PUT "http://SHOKO:8111/api/v3/User/Current/Configuration/anilist-sync" \
    -H "apikey: USER_API_KEY" -H "Content-Type: application/json" \
    -d '{"Enabled": true, "DryRun": true, "AccessToken": "PASTE_TOKEN", "SyncRewatches": false}'
  ```

  An admin can set another user's settings with
  `PUT /api/v3/User/{userID}/Configuration/anilist-sync`.
- **Accounts in the plugin's settings** (Web UI → Settings → plugins →
  AniList Sync). Add an entry with the Shoko username and the same fields.
  The user's own configuration wins when it holds a token.

Start with **Dry run** on. The Shoko log then shows lines like this:

```
Dry run for alice: would send AniList update (mediaId=154587, status=CURRENT, progress=3) for Sousou no Frieren (AniDB 17617); it has PLANNING at 0/28.
```

When those lines look right, turn Dry run off.

### Plugin settings

| Setting | Default |
|---|---|
| Mappings URL | `…/anibridge-mappings/releases/download/v3/mappings.min.json` (plain JSON) |
| Refresh mappings after (hours) | 24 |
| Use Shoko's AniList links | on |
| AniList requests per minute | 30 |
| Wait before syncing (seconds) | 15 |

## Other trackers

All the AniList code is in `AnilistClient`, behind `ITrackerService`. That
interface does two things: find an anime by ID with the user's entry, and
write its progress and status. The watch rules, the queue and the mapping
parser do not depend on AniList. The parser reads `mal:` targets with the
same code.

MyAnimeList is not built. Its API has no implicit-grant token: it needs an
OAuth client, a code exchange with PKCE, and refresh tokens. That makes it a
follow-up, not a small addition.

## Building

The plugin needs the .NET 10 SDK. `dotnet.sh` runs it in Docker
(`mcr.microsoft.com/dotnet/sdk:10.0`) as the current user.

```sh
./dotnet.sh build Shoko.Plugin.AnilistSync.slnx -c Release
./dotnet.sh test tests/Shoko.Plugin.AnilistSync.Tests
./dotnet.sh publish source/Shoko.Plugin.AnilistSync -c Release -r linux-x64 --self-contained false -o out/linux-x64
```

If Docker runs on a host that sees this folder at another path, set
`HOST_ROOT` (this folder) and `HOST_NUGET` (a NuGet cache folder) to their
host paths.

The tests never contact AniList. A fake GraphQL handler stands in for it.

## Installing

1. Stop Shoko.
2. Copy the contents of `out/linux-x64/` into Shoko's data folder, under
   `plugins/AnilistSync/`. For the Docker image, this is
   `/home/shoko/.shoko/Shoko.CLI/plugins/AnilistSync/`.
3. Start Shoko. The log lists `Initialized plugin "AniList Sync"`.
4. Set each user's token as above, with Dry run on.

## License

GPL-3.0-only. See [COPYING](COPYING).
