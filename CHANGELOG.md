# Changelog

## 0.6.0

- **MyAnimeList fallback.** When the mapping file has no MyAnimeList entry
  for an episode (usual for a newly airing season), MyAnimeList now uses the
  MAL ID Shoko stores with the series' linked AniList entry, the same way
  AniList uses Shoko's link. Series the mapping file covers are unchanged.
  Turned off with "Use Shoko's AniList links", like the AniList side.
- **Missed entries are tried again.** A watch that found no matching entry
  is saved and tried again every 6 hours for 30 days, for that tracker only,
  so it syncs by itself once the mapping file has the entry (it is
  downloaded again daily). Kept across restarts; "Never sync this series"
  stops it; the tries that still find nothing stay out of Recent syncs.
- The Connect page no longer says nothing before going live is sent, now that
  Sync my history can send it (and no more double full stop after the time).

## 0.5.0

- **Sync my history.** A button per tracker on the Connect page (and an API)
  sends what you watched in Shoko before going live, once, when you ask. A
  preview comes first and sends nothing. It skips anything the plugin
  already sent and anything the tracker already has, never lowers progress,
  never touches scores and never changes a completed or dropped entry.
  Running it again continues where it stopped, without sending anything
  twice.
- **Callback address.** The default redirect URL now follows the reverse
  proxy's forwarded headers and uses https for public hosts, so OAuth works
  without editing it by hand. A base you set yourself is never replaced.
- **State file.** It now also keeps the furthest progress and status sent to
  each entry, live or by a history sync.

## 0.4.0

- **Second cours.** When Shoko links only the first AniList entry, an
  episode of the second is found through the mapping file instead of being
  dropped.
- **Mapping file.** Target ranges with gaps, `|n` ratios and AniDB specials
  (`anidb:N:S`) mapped to entries of their own are honoured; mismatched
  ranges are still skipped.
- **Never lowers anything.** One check in front of every send keeps
  progress, the rewatch count, the status order and existing dates from
  going backwards on both trackers.
- **Completed** only once an anime has finished airing; progress never
  exceeds the episode count.
- **Mid-series start.** A user at 5 on the tracker who watches 6 gets 6.
- **Rewatches** are told apart from a mark, unmark and mark again, and only
  complete when every episode was watched again.
- **Undo** puts the dates back too, and an undone change is not sent again
  until something changes in Shoko.
- **Restarts** no longer drop waiting or retrying watches; a missing mapping
  file is retried instead of skipped.
- **Connect** is bound to the browser that pressed it (nonce cookie). Press
  Connect on the same address as the callback.
- **MyAnimeList** tokens are refreshed daily in the background; a failed
  refresh, or a refused AniList token, shows "Reconnect needed".
- **AniList rate limit** 25 a minute by default, at most 30;
  X-RateLimit-Remaining and Retry-After are honoured.
- **New per-user options** on the Connect page: resume paused/dropped shows
  (off: their status is left alone, which changes the old behaviour), make
  new entries private (off, AniList only), and a never-sync list of series
  with recent syncs to pick from.
